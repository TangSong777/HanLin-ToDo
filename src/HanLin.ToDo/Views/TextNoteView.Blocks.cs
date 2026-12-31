using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal sealed partial class TextNoteView
{
    private TextNoteInfo? info;
    private bool indexing;
    private int backlinkCount = -1;
    private readonly Popup chooser = new() { AllowsTransparency = true, StaysOpen = false };
    private readonly StackPanel choices = new();
    private readonly List<(Button Button, Action Apply)> actions = [];
    private readonly Button references = Ui.Button("引用与反向链接", () => { }, "search");
    private int selected;
    private string mode = "";
    private readonly TextBox queryBox = Ui.Input("搜索便签、内容块和命令");
    private readonly TextBlock queryTitle = Ui.Text("", 12, "MutedBrush");
    private NoteTableCell? queryCell;
    private NoteMarkup.EditRange queryRange;
    private System.Windows.Documents.TextRange? cellRange;
    private string selectedLabel = "";
    private ICSharpCode.AvalonEdit.Document.ITextSourceVersion? queryVersion;
    private bool composing;
    private bool disconnected;
    private NoteBlock? movingBlock;
    internal Func<bool>? Flush { get; set; }
    internal BlockSnapshot Snapshot() => new(Capture(), editor.Model.Keys);

    private void SetupBlocks(StackPanel formats)
    {
        editor.Workspace.Changed += WorkspaceChanged;
        editor.Document.Changing += ForgetAbandonedMove;
        editor.InsertCellReference += () => Choose("文档");
        references.Click += (_, _) => ShowReferences();
        formats.Children.Add(references);
        var content = new DockPanel();
        queryTitle.Margin = new Thickness(9, 5, 9, 4);
        DockPanel.SetDock(queryTitle, Dock.Top);
        content.Children.Add(queryTitle);
        queryBox.Margin = new Thickness(4);
        queryBox.MaxLength = 4096;
        queryBox.TextChanged += (_, _) => { if (chooser.IsOpen) RefreshChoices(); };
        queryBox.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                chooser.IsOpen = false;
                if (queryCell?.IsLoaded == true) RestoreCellSelection();
                else FocusEditor();
            }
            else if (args.Key is Key.Down or Key.Up && actions.Count > 0)
                SelectChoice((selected + (args.Key == Key.Down ? 1 : -1) + actions.Count) % actions.Count);
            else if (args.Key is Key.Enter or Key.Tab && actions.Count > 0) actions[selected].Apply();
            else return;
            args.Handled = true;
        };
        DockPanel.SetDock(queryBox, Dock.Top);
        content.Children.Add(queryBox);
        content.Children.Add(new ScrollViewer { Content = choices, MaxHeight = 264,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Style = (Style)FindResource("NoteScroll") });
        var pane = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Padding = new Thickness(4), Width = 300, Child = content };
        pane.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        pane.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
        chooser.Child = pane;
        chooser.PlacementTarget = editor.TextArea.TextView;
        chooser.Placement = PlacementMode.RelativePoint;
        chooser.Opened += (_, _) => queryBox.Focus();
        chooser.Closed += (_, _) => { actions.Clear(); choices.Children.Clear(); };
        editor.PreviewMouseDown += (_, _) => chooser.IsOpen = false;
        editor.IsVisibleChanged += (_, _) =>
        {
            if (editor.IsVisible) return;
            chooser.IsOpen = false;
            editor.CloseFormula();
        };
        TextCompositionManager.AddPreviewTextInputStartHandler(editor, (_, args) =>
            composing = args.TextComposition.CompositionText.Length > 0);
        editor.LostKeyboardFocus += (_, _) => composing = false;
        editor.AddHandler(TextCompositionManager.TextInputEvent, new TextCompositionEventHandler((_, _) =>
            composing = false), true);
        editor.TextArea.TextEntered += (_, args) =>
        {
            composing = false;
            if (args.Text.Length > 0 && args.Text[^1] is '[' or '(' or '【' or '（' or '/' or '／')
                DetectTrigger();
        };
    }

    internal void Disconnect()
    {
        disconnected = true;
        editor.CloseFormula();
        chooser.IsOpen = false;
        editor.Workspace.Changed -= WorkspaceChanged;
        editor.Document.Changing -= ForgetAbandonedMove;
    }

    private void QueueIndex()
    {
        if (indexing) return;
        indexing = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // A transfer or metadata commit may have already indexed this edit synchronously.
            if (indexing) IndexDocument();
        }));
    }

    private void IndexDocument()
    {
        indexing = false;
        if (info == null || disconnected) return;
        editor.Workspace.Update(editor.NoteId, info, editor.Model, editor.Document, editor.Attachments, editor.LayoutModel);
    }

    private void WorkspaceChanged(Guid changed)
    {
        int count = editor.Workspace.Backlinks(editor.NoteId).Count;
        if (count != backlinkCount)
        {
            backlinkCount = count;
            references.ToolTip = count == 0 ? "查找原文与反向链接" : $"查看反向链接 · {count} 处";
            references.SetResourceReference(Control.BackgroundProperty, count > 0 ? "TintBrush" : "NoteFooterBrush");
        }
        foreach (var target in editor.LayoutModel.References)
        {
            if (!editor.Workspace.DependsOn(target, changed)) continue;
            editor.RefreshReferences();
            break;
        }
    }

    internal bool Locate(Guid block)
    {
        if (block == default) { editor.ScrollToHome(); editor.Select(0, 0); return true; }
        if (editor.Model.Find(block) is not { } found) return false;
        editor.ScrollToBlock(found, true);
        return true;
    }

    private void ShowReferences()
    {
        var menu = new ContextMenu { Style = (Style)FindResource("SoftMenu"), PlacementTarget = references,
            Placement = PlacementMode.Top, MaxHeight = 360 };
        menu.Items.Add(Ui.MenuEntry("搜索全部便签与内容块", "search", () => Choose("查找")));
        menu.Items.Add(Ui.MenuEntry("复制此便签引用", "link", () => editor.CopyLink(new NoteTarget(editor.NoteId).Markdown(caption.Text))));
        var backlinks = editor.Workspace.Backlinks(editor.NoteId).ToArray();
        var title = Ui.MenuEntry($"反向链接 · {backlinks.Length} 处", "link");
        title.IsEnabled = false;
        menu.Items.Add(title);
        foreach (var item in backlinks)
        {
            var action = Ui.MenuEntry(NoteWorkspace.Compact(item.Context + " · " + item.Label), "open", () => editor.Follow(item.Target));
            action.ToolTip = TextNoteEditor.Preview(item);
            menu.Items.Add(action);
        }
        menu.IsOpen = true;
    }

    private void Move(NoteBlock block, NoteBlock target)
    {
        if (editor.IsReadOnly) return;
        editor.ExpandAll();
        int count = block.Last - block.First;
        bool multiple = editor.Model.AtLine(block.First).Last != block.Last;
        bool reverse = editor.CaretOffset == editor.SelectionStart;
        editor.Model.Move(block, target);
        if (multiple && editor.Model.Find(block.Id) is { } first)
        {
            var last = editor.Model.AtLine(first.First + count);
            editor.SelectBlocks(reverse ? last : first, reverse ? first : last);
        }
        else Locate(block.Id);
    }

    private void MoveBy(NoteBlock block, int delta)
    {
        int line = delta < 0 ? block.First - 1 : block.Last + 1;
        if (line >= 1 && line <= editor.Document.LineCount)
            Move(block, editor.Model.AtLine(line));
    }

    private IEnumerable<(string Name, string Icon, Action Run)> Commands(NoteBlock block)
    {
        yield return ("复制块引用", "link", () => CopyReference(block));
        if (block.Kind == BlockKind.Heading && editor.Model.SectionEnd(block) > block.Last)
            yield return ("折叠或展开章节", "chevron", () => editor.ToggleSection(block));
        if (editor.IsReadOnly) yield break;
        yield return ("复制为新块", "copy", () => Duplicate(block));
        if (block.Length > 0 && editor.Workspace.Search("", false).Any(note => note.Target.Document != editor.NoteId))
            yield return ("移动到其他便签…", "move", () =>
            {
                movingBlock = block;
                Choose("移动");
            });
        if (block.First > 1) yield return ("上移", "up", () => MoveBy(block, -1));
        if (block.Last < editor.Document.LineCount) yield return ("下移", "down", () => MoveBy(block, 1));
        if (block.First == block.Last && block.Kind is not (BlockKind.Attachment or BlockKind.Code))
            yield return ("创建关联待办", "done", () => CreateTask(block));
        yield return ("删除块", "trash", () => { editor.Model.Remove(block); FocusEditor(); });
    }

    private void CopyReference(NoteBlock block)
    {
        if (Flush?.Invoke() == false) return;
        IndexDocument();
        if (editor.Workspace.Resolve(new(editor.NoteId, block.Id)) is { } result)
            editor.CopyLink(result.Markdown);
    }

    private void Duplicate(NoteBlock block)
    {
        editor.Model.Duplicate(block);
        var copy = editor.Model.AtLine(block.Last + 1);
        if (editor.Model.AtLine(block.First).Last != block.Last)
            editor.SelectBlocks(copy, editor.Model.AtLine(block.Last + block.Last - block.First + 1));
        else editor.ScrollToBlock(copy, true);
    }

    private void CreateTask(NoteBlock block)
    {
        IndexDocument();
        var item = editor.Workspace.Resolve(new(editor.NoteId, block.Id));
        if (item == null || item.Preview == "") return;
        if (editor.Workspace.AddTask?.Invoke(item.Label) is { } task)
        {
            editor.Document.Insert(block.End, " " + task.Markdown);
            FocusEditor();
        }
        else ShowNotice("无法创建待办。");
    }

    private bool HandleBlockKey(Key key, ModifierKeys mods)
    {
        if (editor.SourceMode) return false;
        if (editor.HandleBlockSelection(key, mods)) return true;
        if (mods == ModifierKeys.Control && key == Key.A)
        {
            editor.SelectBlockOrDocument();
            return true;
        }
        if (editor.IsReadOnly) return false;
        if (mods == ModifierKeys.None && key == Key.Back && (editor.BackIntoTable() || editor.ClearBlockPrefix()))
            return true;
        const ModifierKeys ctrlShift = ModifierKeys.Control | ModifierKeys.Shift;
        const ModifierKeys ctrlAlt = ModifierKeys.Control | ModifierKeys.Alt;
        string? prefix = (mods, key) switch
        {
            (ctrlAlt, Key.D0) => "",
            (ctrlAlt, >= Key.D1 and <= Key.D6) => new string('#', key - Key.D0) + " ",
            (ModifierKeys.Control, Key.L) => "- [ ] ",
            (ctrlShift, Key.D7) => "1. ",
            (ctrlShift, Key.D8) => "- ",
            (ctrlShift, Key.D9) => "> ",
            (ModifierKeys.Control, Key.O) => MarkdownEditorCore.Table,
            (ctrlShift, Key.K) => MarkdownEditorCore.Fence,
            _ => null
        };
        if (prefix != null)
        {
            ApplyBlockStyle(prefix, new(editor.SelectionStart, editor.SelectionStart + editor.SelectionLength), false, true);
            return true;
        }
        if (mods == ctrlShift && key == Key.L) { editor.ToggleTask(); return true; }
        if (mods == ctrlShift && key == Key.C)
        {
            CopyReference(editor.CurrentBlock);
            return true;
        }
        if (mods == ModifierKeys.Control && key is Key.Up or Key.Down && editor.CurrentBlock is { Kind: BlockKind.Heading } heading)
        {
            editor.SetSectionFolded(heading, key == Key.Up);
            return true;
        }
        if (mods == ModifierKeys.Control && key is Key.K or Key.OemQuestion)
            Choose(key == Key.K ? "文档" : "命令");
        else if (mods == ModifierKeys.Alt && key == Key.OemOpenBrackets) Choose("内容块");
        else if (mods == ModifierKeys.Control && key == Key.D) Duplicate(editor.SelectedBlocks());
        else if (mods is ModifierKeys.Alt or ctrlShift && key is Key.Up or Key.Down)
            MoveBy(editor.SelectedBlocks(), key == Key.Up ? -1 : 1);
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key is Key.A or Key.B)
        {
            var block = editor.SelectedBlocks();
            var line = editor.Document.GetLineByNumber(key == Key.B ? block.First : block.Last);
            string newline = ICSharpCode.AvalonEdit.Document.TextUtilities.GetNewLineFromDocument(editor.Document, line.LineNumber);
            editor.Document.Insert(key == Key.B ? block.Start : block.End, newline);
            editor.Select(key == Key.B ? block.Start : block.End + newline.Length, 0);
            editor.TextArea.Caret.BringCaretToView();
        }
        else if (mods == ModifierKeys.Shift && key == Key.Enter && editor.CurrentBlock.Kind is not (BlockKind.Code or BlockKind.Table or BlockKind.Formula))
        {
            var range = editor.SelectedRange();
            editor.Model.Break(range.Start, range.End - range.Start);
            editor.Select(range.Start + ICSharpCode.AvalonEdit.Document.TextUtilities.GetNewLineFromDocument(
                editor.Document, editor.Document.GetLineByOffset(range.Start).LineNumber).Length, 0);
        }
        else if (key == Key.Tab && mods is ModifierKeys.None or ModifierKeys.Shift &&
            editor.CurrentBlock.Kind is BlockKind.List or BlockKind.Task)
        {
            editor.IndentList(mods == ModifierKeys.Shift);
        }
        else return false;
        return true;
    }

    private void DetectTrigger()
    {
        if (!editor.IsKeyboardFocusWithin || editor.IsReadOnly || editor.SourceMode || disconnected || composing) return;
        if (chooser.IsOpen || Keyboard.FocusedElement is NoteTableCell) return;
        var doc = editor.Document;
        var line = doc.GetLineByOffset(editor.CaretOffset);
        if (!editor.CanFormat(line) || editor.LayoutModel.ForLine(line).Any(mark =>
            mark.Style is "code" or "link" && mark.Start < editor.CaretOffset && mark.End >= editor.CaretOffset)) return;
        var before = doc.GetText(line.Offset, editor.CaretOffset - line.Offset);
        if (before.EndsWith("[[") || before.EndsWith("【【")) Choose("文档", 2);
        else if (before.EndsWith("((") || before.EndsWith("（（")) Choose("内容块", 2);
        else if (before.TrimStart() is "/" or "／") Choose("插入块", 1);
    }

    private void Choose(string kind, int length = 0)
    {
        if (disconnected || ((editor.SourceMode || editor.IsReadOnly) && kind != "查找")) return;
        if (chooser.IsOpen) chooser.IsOpen = false;
        mode = kind;
        queryCell = editor.IsKeyboardFocusWithin ? Keyboard.FocusedElement as NoteTableCell : null;
        if (queryCell != null && kind == "命令")
        {
            editor.ScrollToBlock(editor.CurrentBlock);
            queryCell = null;
        }
        cellRange = queryCell == null ? null : new System.Windows.Documents.TextRange(queryCell.Selection.Start, queryCell.Selection.End);
        queryVersion = editor.Document.Version;
        var range = editor.SelectedRange();
        if (queryCell == null && length == 0 && range.Start == range.End && kind is ("文档" or "内容块"))
        {
            var line = editor.Document.GetLineByOffset(range.Start);
            if (editor.LayoutModel.Tables.ContainsKey(line.LineNumber))
            {
                editor.EnterTable(line.Offset);
                if (Keyboard.FocusedElement is NoteTableCell input)
                {
                    queryCell = input;
                    cellRange = new System.Windows.Documents.TextRange(input.Selection.Start, input.Selection.End);
                }
                else return;
            }
            else if (editor.CanFormat(line))
            {
                int prefix = MarkdownEditorCore.Prefix.Match(editor.Document.GetText(line)).Length;
                if (range.Start < line.Offset + prefix)
                    range = new NoteMarkup.EditRange(line.Offset + prefix, line.Offset + prefix);
            }
        }
        queryRange = length > 0 ? new NoteMarkup.EditRange(editor.CaretOffset - length, editor.CaretOffset) : range;
        selectedLabel = queryCell?.Selection.Text ?? editor.SelectedText;
        if (queryCell == null && length == 0 && kind is ("文档" or "内容块") &&
            (selectedLabel.Contains('\n') || TextNoteAttachmentCatalog.Token.IsMatch(selectedLabel)))
        {
            queryRange = new(queryRange.End, queryRange.End);
            selectedLabel = "";
        }
        if (length > 0) selectedLabel = "";
        var view = editor.TextArea.TextView;
        var caret = editor.TextArea.Caret.CalculateCaretRectangle();
        if (queryCell != null)
        {
            var origin = queryCell.TranslatePoint(new Point(0, queryCell.ActualHeight), view);
            caret = new Rect(origin.X + view.ScrollOffset.X, origin.Y + view.ScrollOffset.Y, 1, 1);
        }
        queryBox.Clear();
        chooser.HorizontalOffset = Math.Max(0, Math.Min(caret.X - view.ScrollOffset.X, view.ActualWidth - 300));
        chooser.VerticalOffset = caret.Bottom - view.ScrollOffset.Y + 3;
        RefreshChoices();
        chooser.IsOpen = true;
    }

    private void RestoreCellSelection()
    {
        if (queryCell == null || cellRange == null) return;
        queryCell.Focus();
        queryCell.Selection.Select(cellRange.Start, cellRange.End);
    }

    private void SelectChoice(int index)
    {
        if (selected >= 0) actions[selected].Button.Background = Brushes.Transparent;
        selected = index;
        var button = actions[index].Button;
        button.SetResourceReference(Control.BackgroundProperty, "TintBrush");
        button.BringIntoView();
    }

    private void ApplyBlockStyle(string prefix, NoteMarkup.EditRange range, bool typed, bool toggle = false)
    {
        if (editor.IsReadOnly || editor.SourceMode) return;
        var doc = editor.Document;
        int first = doc.GetLineByOffset(range.Start).LineNumber;
        int last = doc.GetLineByOffset(Math.Max(range.Start, range.End - 1)).LineNumber;
        if (Enumerable.Range(first, last - first + 1).Any(n => !editor.CanFormat(doc.GetLineByNumber(n)))) return;
        using (doc.RunUpdate())
        {
            if (typed) doc.Remove(range.Start, range.End - range.Start);
            if (!prefix.Contains('\n'))
            {
                editor.SetBlockPrefix(prefix, first, last, toggle);
            }
            else
            {
                var firstLine = doc.GetLineByNumber(first);
                var lastLine = doc.GetLineByNumber(last);
                string nl = ICSharpCode.AvalonEdit.Document.TextUtilities.GetNewLineFromDocument(doc, first);
                bool code = prefix == MarkdownEditorCore.Fence;
                if (code && !typed && range.End > range.Start)
                {
                    int offset = firstLine.Offset;
                    string ticks = "```";
                    var selectedText = doc.GetText(offset, lastLine.EndOffset - offset);
                    while (selectedText.Contains(ticks)) ticks += "`";
                    doc.Insert(lastLine.EndOffset, nl + ticks);
                    doc.Insert(offset, ticks + nl);
                    editor.Select(offset + ticks.Length + nl.Length, 0);
                }
                else
                {
                    bool after = lastLine.Length != 0 && range.Start != firstLine.Offset;
                    int offset = after ? lastLine.EndOffset : firstLine.Offset;
                    bool gap = prefix == "---\n" && (after || firstLine.PreviousLine?.Length > 0);
                    string before = (after ? nl : "") + (gap ? nl : "");
                    var value = before + prefix.ReplaceLineEndings(nl);
                    doc.Insert(offset, value);
                    int place = offset + before.Length;
                    editor.Select(code ? place + 3 + nl.Length : offset + value.Length, 0);
                    first = doc.GetLineByOffset(place).LineNumber;
                }
            }
        }
        FocusEditor();
        if (prefix == MarkdownEditorCore.Table) editor.EnterTable(doc.GetLineByNumber(first).Offset);
        else editor.TextArea.Caret.BringCaretToView();
    }

    private void RefreshChoices()
    {
        queryTitle.Text = mode switch
        {
            "命令" => "块操作",
            "插入块" => "插入块",
            "查找" => "查找原文",
            "移动" => "移动到其他便签",
            "内容块" => "引用内容块或待办",
            _ => "搜索便签，或粘贴网址、文件路径"
        };
        var query = queryBox.Text.Trim();
        selected = -1;
        actions.Clear();
        choices.Children.Clear();
        void Add(string title, string context, string icon, Action run, bool keepOpen = false)
        {
            int index = actions.Count;
            void Apply()
            {
                // Ignore clicks queued before the search results changed.
                if (!chooser.IsOpen || index >= actions.Count || actions[index].Apply != Apply) return;
                if (editor.Document.Version != queryVersion)
                {
                    chooser.IsOpen = false;
                    return;
                }
                if (!keepOpen) chooser.IsOpen = false;
                run();
            }
            var button = Ui.Button(title, Apply);
            button.Background = Brushes.Transparent;
            button.Focusable = false;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            var titleText = Ui.Text(title);
            titleText.TextTrimming = TextTrimming.CharacterEllipsis;
            var stack = new StackPanel { Children = { titleText } };
            if (context != "")
            {
                var sub = Ui.Text(context, 12, "MutedBrush");
                sub.TextTrimming = TextTrimming.CharacterEllipsis;
                stack.Children.Add(sub);
            }
            var symbol = Ui.Glyph(icon);
            symbol.Margin = new Thickness(2, 0, 9, 0);
            symbol.VerticalAlignment = VerticalAlignment.Center;
            button.Content = new DockPanel { Children = { symbol, stack } };
            button.Height = double.NaN;
            button.Padding = new Thickness(9, 5, 9, 5);
            choices.Children.Add(button);
            actions.Add((button, Apply));
        }
        void Insert(string value)
        {
            int start = queryRange.Start, length = queryRange.End - start;
            editor.Document.Replace(start, length, queryRange.Close + value + queryRange.Open);
            editor.Select(start + queryRange.Close.Length + value.Length, 0);
            FocusEditor();
        }
        if (mode is "命令" or "插入块")
        {
            if (mode == "命令")
            {
                foreach (var (name, icon, run) in Commands(editor.CurrentBlock))
                    if (name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                        Add(name, "当前块", icon, run);
            }
            foreach (var style in MarkdownEditorCore.Styles.Where(item => item.Name.Contains(query)))
            {
                var icon = style.Text switch
                {
                    ['#', ..] => "heading",
                    "- " => "bullets",
                    "1. " => "numbered",
                    "- [ ] " => "done",
                    "> " => "quote",
                    "---\n" => "divider",
                    MarkdownEditorCore.Fence => "code",
                    MarkdownEditorCore.Table => "table",
                    _ => "align-left"
                };
                Add(style.Name, MarkdownEditorCore.Shortcut(style.Text), icon,
                    () => ApplyBlockStyle(style.Text, queryRange, mode == "插入块"));
            }
            if ("行内公式 LaTeX".Contains(query, StringComparison.OrdinalIgnoreCase))
                Add("行内公式", "Ctrl+M", "math", () => editor.InsertFormula(false, mode == "插入块" ? queryRange : null));
            if ("公式块 LaTeX".Contains(query, StringComparison.OrdinalIgnoreCase))
                Add("公式块", "Ctrl+Alt+M", "math-block", () => editor.InsertFormula(true, mode == "插入块" ? queryRange : null));
            if (editor.SelectionLength == 0 && "图像".Contains(query)) Add("图像", "", "image", () => { Insert(""); ChooseImage(); });
            if ("文档引用".Contains(query)) Add("文档引用", "", "link", () => { if (editor.SelectionLength == 0) Insert(""); Choose("文档"); });
            if ("内容块引用".Contains(query)) Add("内容块引用", "", "blocks", () => { if (editor.SelectionLength == 0) Insert(""); Choose("内容块"); });
        }
        else
        {
            if (mode == "文档" && NoteLink.TryAddress(query, selectedLabel, out var link))
                Add("插入链接", link.Url, "link", () =>
                {
                    if (queryCell == null) Insert(link.Source);
                    else
                    {
                        RestoreCellSelection();
                        queryCell.InsertLink(link.Label, link.Url, link.Source);
                    }
                });
            var results = mode == "查找"
                ? editor.Workspace.Search(query, false).Concat(editor.Workspace.Search(query, true)).Take(60)
                : editor.Workspace.Search(query, mode == "内容块")
                    .Where(item => mode != "移动" || item.Target.Document != editor.NoteId).Take(40);
            foreach (var item in results)
            {
                var icon = item.Target.Task ? "done" : item.Target.Block == default ? "file" : "blocks";
                Add(item.Label, item.Context, icon, () =>
                {
                    if (mode == "查找") editor.Follow(item.Target);
                    else if (mode == "移动" && movingBlock != null)
                    {
                        var destination = editor.Workspace.OpenEditor?.Invoke(item.Target.Document);
                        if (destination == null || !Transfer(movingBlock, destination))
                            ShowNotice("移动失败，原文已保留。");
                        else editor.Follow(new NoteTarget(item.Target.Document, movingBlock.Id));
                    }
                    else if (queryCell != null)
                    {
                        RestoreCellSelection();
                        queryCell.InsertReference(item);
                    }
                    else Insert(selectedLabel.Length > 0 ? item.Target.Markdown(selectedLabel, "?fixed") : item.Markdown);
                });
            }
            if (mode == "文档") Add("搜索内容块与待办", "", "search", () =>
            {
                mode = "内容块";
                RefreshChoices();
                queryBox.Focus();
            }, keepOpen: true);
        }
        if (actions.Count == 0) choices.Children.Add(Ui.Text("没有匹配项", 13, "MutedBrush"));
        else SelectChoice(0);
    }
}
