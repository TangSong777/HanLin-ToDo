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
    private readonly TextBlock noTextNotes = Ui.Text("暂无便签", 13, "MutedBrush");
    private readonly Dictionary<Guid, TextNoteRow> textNoteItems = new();
    private Button textNoteDisclosure = null!;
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
        textNoteGroup.Children.Add(textNoteDisclosure);
        textNoteGroup.Children.Add(textNoteRows);
        noTextNotes.Margin = new Thickness(6, 4, 6, 7);
        textNoteGroup.Children.Add(noTextNotes);
        taskList.Children.Add(textNoteGroup);
    }

    public void SetTextNoteEntries(IEnumerable<(Guid Id, string Title)> entries)
    {
        if (rowDrag?.DropArea == textNoteRows)
            ClearRowDrag();
        textNoteRows.Children.Clear();
        textNoteItems.Clear();
        foreach (var (id, title) in entries)
        {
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
            var glyph = Ui.Glyph("file");
            glyph.Width = glyph.Height = 15;
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            glyph.VerticalAlignment = VerticalAlignment.Center;
            body.Children.Add(glyph);
            var titleText = Ui.Text(title, settings.Theme.Size, "InkBrush");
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
            menu.Items.Add(Menu("重命名", () => TextNoteRenameRequested?.Invoke(id), icon: "pencil", gesture: "F2"));
            menu.Items.Add(MenuDivider());
            var remove = Menu("移到回收站", () => TextNoteDeleteRequested?.Invoke(id, true),
                icon: "trash", gesture: "Delete");
            remove.SetResourceReference(Control.ForegroundProperty, "OverdueBrush");
            menu.Items.Add(remove);
            face.ContextMenu = menu;
            AutomationProperties.SetHelpText(open, "双击或按 Enter 打开，F2 重命名，Delete 移到回收站");
            textNoteRows.Children.Add(face);
            textNoteItems.Add(id, new TextNoteRow(open, titleText, header, handle));
            UpdateTextNoteTitle(id, title);
        }
        UpdateTextNoteDisclosure();
    }

    public void UpdateTextNoteTitle(Guid id, string title)
    {
        if (!textNoteItems.TryGetValue(id, out var item))
            return;
        item.Title.Text = title;
        item.OpenButton.AutomationName("文本便签 " + title);
        item.OpenButton.ToolTip = title + " · 双击打开";
        item.Handle.AutomationName("拖动排序 " + title);
    }

    public void RevealTextNoteEntry(Guid id)
    {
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
            item.Title.FontSize = settings.Theme.Size;
        }
    }

    private void UpdateTextNoteDisclosure()
    {
        int count = textNoteItems.Count;
        textNoteGroup.Visibility = ActiveView == TodoViews.Trash && SearchQuery.Length == 0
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
