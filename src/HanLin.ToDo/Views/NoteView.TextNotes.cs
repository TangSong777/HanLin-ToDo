using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace HanLin.ToDo;

internal sealed partial class NoteView
{
    private sealed record TextNoteRow(Button OpenButton, TextBlock Title, Grid Header, Thumb Handle);

    private readonly StackPanel textNoteGroup = new();
    private readonly StackPanel textNoteRows = new();
    private readonly TextBlock noTextNotes = Label("暂无便签", 13, "MutedBrush");
    private readonly Dictionary<Guid, TextNoteRow> textNoteItems = new();
    private Button textNoteDisclosure = null!;
    private Button archiveFilter = null!;
    private readonly TextBlock archiveLabel = Label("", 12, "MutedBrush");
    private string? selectedArchive;
    private (Guid Id, TextNoteInfo Info)[] allEntries = [];
    public event Action<Guid>? TextNoteArchiveRequested;
    private bool textNotesExpanded = true;

    public event Action<Guid>? TextNoteOpenRequested;
    public event Action<Guid>? TextNoteRenameRequested;
    public event Action<Guid, bool>? TextNoteDeleteRequested;
    public Func<Guid, int, bool>? SaveTextNoteOrder { get; set; }

    private void AddTextNoteGroup()
    {
        textNoteDisclosure = CreateGroupButton("便签", () =>
        {
            textNotesExpanded = !textNotesExpanded;
            UpdateTextNoteDisclosure();
        });
        var bar = new DockPanel();
        archiveFilter = Ui.Button("未归档", ChooseArchive);
        archiveFilter.SetResourceReference(Control.FontSizeProperty, "NoteSize12");
        archiveFilter.MaxWidth = 115;
        archiveLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        var arrow = Label(" ⌄", 12, "MutedBrush");
        DockPanel.SetDock(arrow, Dock.Right);
        archiveFilter.Content = new DockPanel { Children = { arrow, archiveLabel } };
        archiveFilter.Cursor = Cursors.Hand;
        archiveFilter.SetResourceReference(Control.ForegroundProperty, "MutedBrush");
        DockPanel.SetDock(archiveFilter, Dock.Right);
        bar.Children.Add(archiveFilter);
        bar.Children.Add(textNoteDisclosure);
        bar.SizeChanged += (_, args) =>
        {
            bool compact = args.NewSize.Width < 160;
            if (compact) archiveFilter.Padding = new Thickness(4);
            else archiveFilter.ClearValue(Control.PaddingProperty);
            archiveLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        };
        textNoteGroup.Children.Add(bar);
        textNoteGroup.Children.Add(textNoteRows);
        noTextNotes.Margin = new Thickness(6, 4, 6, 7);
        textNoteGroup.Children.Add(noTextNotes);
        taskList.Children.Add(textNoteGroup);
    }

    private void ChooseArchive()
    {
        var menu = CreateMenu();
        void Add(string? category, int count)
        {
            menu.Items.Add(Menu($"{category ?? "未归档"}  {count}", () =>
            {
                selectedArchive = category;
                textNotesExpanded = true;
                RenderNotes();
            }, category == null ? "file" : "archive", category == selectedArchive));
        }
        Add(null, allEntries.Count(entry => entry.Info.Archive is null));
        foreach (var group in allEntries.Where(e => e.Info.Archive is not null)
                     .GroupBy(e => e.Info.Archive).OrderBy(g => g.Key))
            Add(group.Key, group.Count());
        menu.PlacementTarget = archiveFilter;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    public void SetTextNoteEntries(IEnumerable<(Guid Id, TextNoteInfo Info)> entries)
    {
        allEntries = entries.ToArray();
        if (!allEntries.Any(e => e.Info.Archive == selectedArchive))
            selectedArchive = null;
        RenderNotes();
    }

    internal NoteWorkspace? References { get; set; }

    private void AddBacklinks(ContextMenu menu, Guid id, bool task)
    {
        if (References == null) return;
        var sources = References.Backlinks(id, task).ToArray();
        if (sources.Length == 0) return;
        var branch = Ui.MenuEntry($"反向链接 · {sources.Length} 处", "link");
        foreach (var source in sources)
        {
            var item = Menu(NoteWorkspace.Compact(source.Context + " · " + source.Label), () =>
            {
                if (References.Navigate?.Invoke(source.Target) != true) ShowNotice("暂时无法定位原文。");
            }, "open");
            item.ToolTip = TextNoteEditor.Preview(source);
            branch.Items.Add(item);
        }
        menu.Items.Add(branch);
    }

    private void CopyReference(NoteTarget target, string label)
    {
        try { Clipboard.SetText(target.Markdown(label)); }
        catch (System.Runtime.InteropServices.ExternalException) { ShowNotice("剪贴板正忙"); }
    }

    private void RenderNotes()
    {
        var label = selectedArchive ?? "未归档";
        archiveLabel.Text = label;
        archiveFilter.ToolTip = "切换便签分类 · " + label;
        archiveFilter.AutomationName("切换便签分类 " + label);
        if (rowDrag?.DropArea == textNoteRows)
            ClearRowDrag();
        textNoteRows.Children.Clear();
        textNoteItems.Clear();
        foreach (var (id, info) in allEntries.Where(entry => entry.Info.Archive == selectedArchive))
        {
            var title = info.Title;
            var header = CreateRowHeader();
            var face = new Border { Child = header, Style = rowStyles!.Value.Row };
            face.SetResourceReference(BorderBrushProperty, "LineBrush");
            var handle = CreateRowHandle(title, face, textNoteRows, move => MoveTextNote(id, face, move), limitToGroup: true);
            header.Children.Add(handle);

            var open = Ui.Button("", () => TextNoteOpenRequested?.Invoke(id));
            open.Style = (Style)Application.Current.FindResource("SoftTextNoteOpen");
            open.Cursor = Cursors.Hand;
            Grid.SetColumn(open, 1);
            Grid.SetColumnSpan(open, 3);
            header.Children.Add(open);

            var body = new Grid();
            body.ColumnDefinitions.Add(new() { Width = new GridLength(RowIconWidth) });
            body.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            body.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var date = Label(info.Date.ToString("MM.dd"), 11, "MutedBrush");
            date.VerticalAlignment = VerticalAlignment.Center;
            date.Margin = new Thickness(4, 0, 8, 0);
            Grid.SetColumn(date, 2);
            body.Children.Add(date);
            var glyph = Ui.Glyph("file");
            body.SizeChanged += (_, args) =>
            {
                bool compact = args.NewSize.Width < 110;
                glyph.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                body.ColumnDefinitions[0].Width = new GridLength(compact ? 0 : RowIconWidth);
                date.Visibility = args.NewSize.Width < 146 ? Visibility.Collapsed : Visibility.Visible;
            };
            glyph.Width = glyph.Height = 15;
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            glyph.VerticalAlignment = VerticalAlignment.Center;
            body.Children.Add(glyph);
            var titleText = Ui.Text(title, TypeSizes.Body, "InkBrush");
            titleText.TextTrimming = TextTrimming.CharacterEllipsis;
            titleText.Margin = RowTitlePadding;
            titleText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(titleText, 1);
            body.Children.Add(titleText);
            open.Content = body;

            open.PreviewMouseLeftButtonDown += (_, args) =>
            {
                // The separate handle owns drag capture. A click here only focuses the opener.
                args.Handled = true;
                open.Focus();
                if (args.ClickCount == 2)
                    TextNoteOpenRequested?.Invoke(id);
            };
            void HandleShortcut(KeyEventArgs args, ContextMenu? activeMenu)
            {
                if (args.KeyboardDevice.Modifiers != ModifierKeys.None)
                    return;
                Action? action = args.Key switch
                {
                    Key.Delete => () => TextNoteDeleteRequested?.Invoke(id, false),
                    Key.F2 => () => TextNoteRenameRequested?.Invoke(id),
                    Key.Enter when activeMenu is null => () => TextNoteOpenRequested?.Invoke(id),
                    _ => null
                };
                if (action is not null)
                    RunRowShortcut(args, open, action, activeMenu);
            }

            open.PreviewKeyDown += (_, args) => HandleShortcut(args, null);
            var menu = CreateMenu();
            menu.KeyDown += (_, args) => HandleShortcut(args, menu);
            menu.Items.Add(Menu("打开便签", () => TextNoteOpenRequested?.Invoke(id), icon: "file"));
            menu.Items.Add(Menu("复制便签引用", () => CopyReference(new NoteTarget(id), info.Title), icon: "link"));
            menu.Items.Add(Menu("重命名", () => TextNoteRenameRequested?.Invoke(id), icon: "pencil", gesture: "F2"));
            menu.Items.Add(Menu(info.Archive is null ? "归档到…" : "更改归档…",
                () => TextNoteArchiveRequested?.Invoke(id), icon: "archive"));
            menu.Items.Add(MenuDivider());
            var remove = Menu("移到回收站", () => TextNoteDeleteRequested?.Invoke(id, true),
                icon: "trash", gesture: "Delete");
            remove.SetResourceReference(Control.ForegroundProperty, "OverdueBrush");
            menu.Items.Add(remove);
            int staticItems = menu.Items.Count;
            menu.Opened += (_, _) =>
            {
                while (menu.Items.Count > staticItems) menu.Items.RemoveAt(staticItems);
                AddBacklinks(menu, id, false);
            };
            face.ContextMenu = menu;
            AutomationProperties.SetHelpText(open, "双击或按 Enter 打开，F2 重命名，Delete 移到回收站");
            textNoteRows.Children.Add(face);
            textNoteItems.Add(id, new TextNoteRow(open, titleText, header, handle));
            open.AutomationName("文本便签 " + title);
            open.ToolTip = $"{title} · {info.Date:yyyy.MM.dd} · 双击打开";
            handle.AutomationName("拖动排序 " + title);
        }
        UpdateTextNoteDisclosure();
    }

    public void RevealTextNoteEntry(Guid id)
    {
        if (SearchQuery.Length > 0)
            CloseSearch();
        var category = allEntries.FirstOrDefault(entry => entry.Id == id).Info?.Archive;
        if (selectedArchive != category)
        {
            selectedArchive = category;
            RenderNotes();
        }
        textNotesExpanded = true;
        UpdateTextNoteDisclosure();
        if (textNoteItems.TryGetValue(id, out var item))
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (item.OpenButton.IsVisible)
                    item.OpenButton.BringIntoView();
            }));
    }

    private void MoveTextNote(Guid id, Border face, RowMove move)
    {
        if (SaveTextNoteOrder?.Invoke(id, move.To) != true)
            return;
        var handle = textNoteItems[id].Handle;
        var visible = allEntries.Where(e => e.Info.Archive == selectedArchive).ToList();
        var moved = visible[move.From];
        visible.RemoveAt(move.From);
        visible.Insert(move.To, moved);
        int index = 0;
        allEntries = allEntries.Select(e => e.Info.Archive == selectedArchive ? visible[index++] : e).ToArray();
        bool keepFocus = handle.IsKeyboardFocused;
        textNoteRows.Children.RemoveAt(move.From);
        textNoteRows.Children.Insert(move.To, face);
        AnimateRowMove(textNoteRows.Children.OfType<Border>(), move);
        if (keepFocus)
            handle.Focus();
    }

    private void UpdateTextNoteLayout()
    {
        foreach (var item in textNoteItems.Values)
        {
            item.Header.Margin = RowHeaderMargin;
            item.Title.FontSize = TypeSizes.Body;
        }
    }

    private void UpdateTextNoteDisclosure()
    {
        int count = textNoteItems.Count;
        textNoteGroup.Visibility = ActiveView == TodoViews.Trash || SearchQuery.Length > 0
            ? Visibility.Collapsed : Visibility.Visible;
        textNoteRows.Visibility = textNotesExpanded ? Visibility.Visible : Visibility.Collapsed;
        noTextNotes.Visibility = textNotesExpanded && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rowDrag?.DropArea == textNoteRows && (!textNotesExpanded || !CanReorder))
            ClearRowDrag();
        foreach (var item in textNoteItems.Values)
            item.Handle.Visibility = CanReorder ? Visibility.Visible : Visibility.Hidden;
        LabelGroup(textNoteDisclosure, "便签", count, textNotesExpanded);
    }
}
