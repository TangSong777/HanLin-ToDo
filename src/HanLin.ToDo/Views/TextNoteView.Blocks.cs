using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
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
    private int triggerStart;
    private int triggerLength;
    private NoteMarkup.EditRange queryRange;
    private System.Windows.Documents.TextRange? cellRange;
    private string selectedLabel = "";
    private ICSharpCode.AvalonEdit.Document.ITextSourceVersion? queryVersion;
    private bool composing;
    private bool disconnected;
    private Button grip = null!;
    private NoteBlock? hovered;
    private NoteBlock? movingBlock;
    private Point? dragging;
    private NoteBlock? dragTarget;
    private readonly Border dropLine = new() { Height = 2, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        VerticalAlignment = VerticalAlignment.Top };
    internal Func<bool>? Flush { get; set; }
    internal BlockSnapshot Snapshot() => new(Capture(), editor.Model.Keys);

    internal static MenuItem BlockItem(string label, Action run)
    {
        var item = new MenuItem { Header = Ui.Text(label), Style = (Style)Application.Current.FindResource("SoftMenuItem") };
        item.AutomationName(label);
        item.Click += (_, _) => run();
        return item;
    }

    private void SetupBlocks(Grid body, StackPanel formats)
    {
        editor.Workspace.Changed += WorkspaceChanged;
        editor.Document.Changing += ForgetAbandonedMove;
        editor.InsertCellReference += () => Choose("文档");
        references.Click += (_, _) => ShowReferences();
        formats.Children.Add(references);
        editor.Margin = new Thickness(19, 5, 6, 4);
        hint.Margin = new Thickness(19, 8, 0, 0);
        grip = Ui.Button("选择内容块 · 拖动排序 · 右键更多操作", () => { }, "grip");
        grip.HorizontalAlignment = HorizontalAlignment.Left;
        grip.VerticalAlignment = VerticalAlignment.Top;
        grip.Width = 18;
        grip.Height = 22;
        grip.Padding = new Thickness(3);
        grip.Cursor = Cursors.Hand;
        grip.Focusable = false;
        grip.Visibility = Visibility.Collapsed;
        body.Children.Add(grip);
        dropLine.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        body.Children.Add(dropLine);
        body.PreviewMouseMove += (_, args) => TrackBlock(args.GetPosition(editor.TextArea.TextView));
        body.MouseLeave += (_, _) => { if (dragging == null) grip.Visibility = Visibility.Collapsed; };
        editor.TextArea.TextView.ScrollOffsetChanged += (_, _) =>
        {
            if (dragging == null) grip.Visibility = Visibility.Collapsed;
        };
        grip.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (hovered == null) return;
            args.Handled = true;
            if (grip.CaptureMouse()) dragging = args.GetPosition(editor.TextArea.TextView);
        };
        grip.LostMouseCapture += (_, _) =>
        {
            dragging = null;
            dragTarget = null;
            dropLine.Visibility = Visibility.Collapsed;
        };
        grip.PreviewMouseLeftButtonUp += (_, args) =>
        {
            var target = dragTarget;
            var source = hovered;
            grip.ReleaseMouseCapture();
            args.Handled = true;
            if (source == null || !editor.Model.Blocks.Contains(source)) return;
            if (target != null && target != source && editor.Model.Blocks.Contains(target)) Move(source, target);
            else
            {
                FocusEditor();
                var anchor = Keyboard.Modifiers == ModifierKeys.Shift
                    ? editor.Model.AtLine(editor.Document.GetLineByOffset(editor.SelectionStart).LineNumber) : source;
                editor.SelectBlocks(anchor, source);
            }
        };
        grip.PreviewMouseRightButtonDown += (_, args) =>
        {
            args.Handled = true;
            if (hovered == null || !editor.Model.Blocks.Contains(hovered)) return;
            var menu = new ContextMenu { Style = (Style)FindResource("SoftMenu"), PlacementTarget = grip,
                Placement = PlacementMode.MousePoint };
            var version = editor.Document.Version;
            foreach (var (name, run) in Commands(hovered))
                menu.Items.Add(BlockItem(name, () => { if (version == editor.Document.Version) run(); }));
            menu.IsOpen = true;
        };

        var content = new DockPanel();
        queryTitle.Margin = new Thickness(9, 5, 9, 4);
        DockPanel.SetDock(queryTitle, Dock.Top);
        content.Children.Add(queryTitle);
        queryBox.Margin = new Thickness(4);
        queryBox.MaxLength = 128;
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
        editor.IsVisibleChanged += (_, _) => { if (!editor.IsVisible) chooser.IsOpen = false; };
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

    private void TrackBlock(Point point)
    {
        var view = editor.TextArea.TextView;
        if (!view.VisualLinesValid || editor.SourceMode || point.Y < 0 || point.Y > view.ActualHeight)
        {
            grip.Visibility = Visibility.Collapsed;
            return;
        }
        var line = view.GetDocumentLineByVisualTop(point.Y + view.ScrollOffset.Y);
        var block = editor.Model.AtLine(line.LineNumber);
        double top = view.GetVisualTopByDocumentLine(block.First) - view.ScrollOffset.Y + editor.Margin.Top;
        if (dragging is Point origin)
        {
            if (Math.Abs(point.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dragTarget = block;
            if (hovered?.First < block.First)
                top = (block.Last == editor.Document.LineCount ? view.DocumentHeight :
                    view.GetVisualTopByDocumentLine(block.Last + 1)) - view.ScrollOffset.Y + editor.Margin.Top;
            dropLine.Margin = new Thickness(18, Math.Max(0, top), 8, 0);
            dropLine.Visibility = Visibility.Visible;
            return;
        }
        hovered = block;
        grip.Margin = new Thickness(0, Math.Max(1, top), 0, 0);
        grip.Visibility = Visibility.Visible;
    }

    internal void Disconnect()
    {
        disconnected = true;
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
        menu.Items.Add(BlockItem("搜索全部便签与内容块", () => Choose("查找")));
        menu.Items.Add(BlockItem("复制此便签引用", () => editor.CopyLink(new NoteTarget(editor.NoteId).Markdown(caption.Text))));
        var backlinks = editor.Workspace.Backlinks(editor.NoteId).ToArray();
        var title = BlockItem($"反向链接 · {backlinks.Length} 处", () => { });
        title.IsEnabled = false;
        menu.Items.Add(title);
        foreach (var item in backlinks)
        {
            var action = BlockItem(NoteWorkspace.Compact(item.Context + " · " + item.Label), () => editor.Follow(item.Target));
            action.ToolTip = TextNoteEditor.Preview(item);
            menu.Items.Add(action);
        }
        menu.IsOpen = true;
    }

    private void Move(NoteBlock block, NoteBlock target)
    {
        if (editor.IsReadOnly) return;
        editor.ExpandAll();
        editor.Model.Move(block, target);
        Locate(block.Id);
    }

    private void MoveBy(NoteBlock block, int delta)
    {
        var blocks = editor.Model.Blocks;
        int index = blocks.ToList().IndexOf(block) + delta;
        if (index >= 0 && index < blocks.Count) Move(block, blocks[index]);
    }

    private IEnumerable<(string Name, Action Run)> Commands(NoteBlock block)
    {
        yield return ("复制块引用", () =>
        {
            if (Flush?.Invoke() == false) return;
            IndexDocument();
            if (editor.Workspace.Resolve(new(editor.NoteId, block.Id)) is { } result)
                editor.CopyLink(result.Markdown);
        });
        if (block.Kind == BlockKind.Heading && editor.Model.SectionEnd(block) > block.Last)
            yield return ("折叠或展开章节", () => editor.ToggleSection(block));
        if (editor.IsReadOnly) yield break;
        yield return ("复制为新块", () => Duplicate(block));
        if (block.Length > 0 && editor.Workspace.Search("", false).Any(note => note.Target.Document != editor.NoteId))
            yield return ("移动到其他便签…", () =>
            {
                movingBlock = block;
                Choose("移动");
            });
        if (block.First > 1) yield return ("上移", () => MoveBy(block, -1));
        if (block.Last < editor.Document.LineCount) yield return ("下移", () => MoveBy(block, 1));
        if (block.First == block.Last && block.Kind is not (BlockKind.Attachment or BlockKind.Code))
        {
            foreach (var option in Styles.Take(8))
                yield return ("转换为" + option.Name, () => ConvertBlock(block, option.Text));
            yield return ("创建关联待办", () => CreateTask(block));
        }
        yield return ("删除块", () => { editor.Model.Remove(block); FocusEditor(); });
    }

    private void Duplicate(NoteBlock block)
    {
        editor.Model.Duplicate(block);
        editor.ScrollToBlock(editor.Model.AtLine(block.Last + 1), true);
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

    private static readonly Regex BlockPrefix = new(@"^\s*(?:#{1,6}|>|[-*+]|\d+[.)])\s+(?:\[[ xX]\]\s+)?");

    private void ConvertBlock(NoteBlock block, string prefix)
    {
        var doc = editor.Document;
        var before = BlockPrefix.Match(doc.GetText(block.Start, block.Length));
        doc.Replace(block.Start, before.Length, prefix);
        editor.Select(block.Start + prefix.Length, 0);
        FocusEditor();
    }

    private static readonly (string Name, string Text)[] Styles =
    [
        ("正文", ""), ("一级标题", "# "), ("二级标题", "## "), ("三级标题", "### "),
        ("无序列表", "- "), ("有序列表", "1. "), ("待办复选框", "- [ ] "), ("引用段落", "> "),
        ("分割线", "---\n"), ("代码块", "```\n\n```\n"), ("表格", "| 列一 | 列二 |\n| --- | --- |\n|  |  |\n")
    ];

    private bool HandleBlockKey(KeyEventArgs args)
    {
        var mods = Keyboard.Modifiers;
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (editor.SourceMode) return false;
        if (NoteTableCell.From(args.OriginalSource) != null && !(mods == ModifierKeys.Control && key == Key.K)) return false;
        if (editor.HandleBlockSelection(key, mods)) return args.Handled = true;
        if (mods == ModifierKeys.Control && key == Key.A)
        {
            editor.SelectBlockOrDocument();
            return args.Handled = true;
        }
        if (editor.IsReadOnly) return false;
        if (mods == ModifierKeys.None && key == Key.Back && (editor.BackIntoTable() || ClearBlockPrefix()))
            return args.Handled = true;
        if (mods == ModifierKeys.Control && key is Key.K or Key.OemQuestion)
            Choose(key == Key.K ? "文档" : "命令");
        else if (mods == ModifierKeys.Control && key == Key.D) Duplicate(editor.CurrentBlock);
        else if (mods == ModifierKeys.Alt && key is Key.Up or Key.Down)
            MoveBy(editor.CurrentBlock, key == Key.Up ? -1 : 1);
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key is Key.A or Key.B)
        {
            var block = editor.CurrentBlock;
            var line = editor.Document.GetLineByNumber(key == Key.B ? block.First : block.Last);
            string newline = ICSharpCode.AvalonEdit.Document.TextUtilities.GetNewLineFromDocument(editor.Document, line.LineNumber);
            editor.Document.Insert(key == Key.B ? block.Start : block.End, newline);
            editor.Select(key == Key.B ? block.Start : block.End + newline.Length, 0);
            editor.TextArea.Caret.BringCaretToView();
        }
        else if (mods == ModifierKeys.Shift && key == Key.Enter && editor.CurrentBlock.Kind is not (BlockKind.Code or BlockKind.Table))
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
        return args.Handled = true;
    }

    private bool ClearBlockPrefix()
    {
        if (editor.SelectionLength != 0) return false;
        var block = editor.CurrentBlock;
        if (block.Kind is not (BlockKind.Heading or BlockKind.List or BlockKind.Task or BlockKind.Quote)) return false;
        var line = editor.Document.GetLineByNumber(block.First);
        var prefix = BlockPrefix.Match(editor.Document.GetText(line));
        if (!prefix.Success || editor.CaretOffset != block.Start + prefix.Length) return false;
        if (block.Kind is BlockKind.List or BlockKind.Task && block.Level > 0) editor.IndentList(true);
        else editor.Document.Remove(block.Start, prefix.Length);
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
        else if (before.TrimStart() is "/" or "／") Choose("命令", 1);
    }

    private void Choose(string kind, int length = 0)
    {
        if ((editor.SourceMode || editor.IsReadOnly) && kind != "查找") return;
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
                int prefix = BlockPrefix.Match(editor.Document.GetText(line)).Length;
                if (range.Start < line.Offset + prefix)
                    range = new NoteMarkup.EditRange(line.Offset + prefix, line.Offset + prefix);
            }
        }
        queryRange = length > 0 ? new NoteMarkup.EditRange(editor.CaretOffset - length, editor.CaretOffset) : range;
        triggerStart = queryRange.Start;
        triggerLength = queryRange.End - queryRange.Start;
        selectedLabel = queryCell?.Selection.Text ?? editor.SelectedText;
        if (queryCell == null && length == 0 && kind is ("文档" or "内容块") &&
            (selectedLabel.Contains('\n') || TextNoteAttachmentCatalog.Token.IsMatch(selectedLabel)))
        {
            triggerStart = queryRange.End;
            triggerLength = 0;
            queryRange = new(triggerStart, triggerStart);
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
        selected = index;
        for (int i = 0; i < actions.Count; i++)
        {
            var button = actions[i].Button;
            if (i == index) button.SetResourceReference(Control.BackgroundProperty, "TintBrush");
            else button.Background = Brushes.Transparent;
        }
        if (index < actions.Count) actions[index].Button.BringIntoView();
    }

    private void ApplyBlockStyle(string prefix)
    {
        var doc = editor.Document;
        int first = doc.GetLineByOffset(triggerStart).LineNumber;
        int last = doc.GetLineByOffset(triggerStart + Math.Max(0, triggerLength - 1)).LineNumber;
        bool typed = triggerLength == 1 && doc.GetCharAt(triggerStart) is '/' or '／' && editor.SelectionLength == 0;
        if (Enumerable.Range(first, last - first + 1).Any(n => !editor.CanFormat(doc.GetLineByNumber(n)))) return;
        using (doc.RunUpdate())
        {
            if (typed) doc.Remove(triggerStart, 1);
            if (!prefix.Contains('\n'))
            {
                for (int n = last; n >= first; n--)
                {
                    var line = doc.GetLineByNumber(n);
                    int count = BlockPrefix.Match(doc.GetText(line)).Length;
                    doc.Replace(line.Offset, count, prefix);
                }
                editor.Select(doc.GetLineByNumber(last).EndOffset, 0);
            }
            else
            {
                int offset = doc.GetLineByNumber(first).Offset;
                if (prefix.StartsWith("```") && !typed && triggerLength > 0)
                {
                    doc.Insert(doc.GetLineByNumber(last).EndOffset, "\n```");
                    doc.Insert(offset, "```\n");
                }
                else
                {
                    if (prefix.StartsWith('|') && first > 1 && doc.GetLineByNumber(first-1).Length > 0)
                        prefix = "\n" + prefix;
                    if (prefix.Contains('|') && doc.GetLineByNumber(first).Length > 0) prefix += "\n";
                    doc.Insert(offset, prefix);
                }
                editor.Select(offset + (prefix.StartsWith("```") ? 4 : prefix.Length), 0);
            }
        }
        FocusEditor();
        if (prefix.Contains('|')) editor.EnterTable(doc.GetLineByNumber(first + (prefix.StartsWith('\n') ? 1 : 0)).Offset);
    }

    private void RefreshChoices()
    {
        queryTitle.Text = mode switch
        {
            "命令" => "插入块",
            "查找" => "查找原文",
            "移动" => "移动到其他便签",
            "内容块" => "引用内容块或待办",
            _ => "引用便签"
        };
        var query = queryBox.Text.Trim();
        actions.Clear();
        choices.Children.Clear();
        void Add(string title, string context, Action run, bool keepOpen = false)
        {
            var button = Ui.Button(title, () =>
            {
                if (!keepOpen) chooser.IsOpen = false;
                if (editor.Document.Version == queryVersion) run();
                else chooser.IsOpen = false;
            });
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
            button.Content = stack;
            button.Height = double.NaN;
            button.Padding = new Thickness(9, 5, 9, 5);
            choices.Children.Add(button);
            actions.Add((button, () => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
        }
        int start = triggerStart, length = triggerLength;
        void Insert(string value)
        {
            editor.Document.Replace(start, length, queryRange.Close + value + queryRange.Open);
            editor.Select(start + queryRange.Close.Length + value.Length, 0);
            FocusEditor();
        }
        if (mode == "命令")
        {
            foreach (var style in Styles.Where(item => item.Name.Contains(query)))
                Add(style.Name, "", () => ApplyBlockStyle(style.Text));
            if (editor.SelectionLength == 0 && "图像".Contains(query)) Add("图像", "", () => { Insert(""); ChooseImage(); });
            if ("文档引用".Contains(query)) Add("文档引用", "", () => { if (editor.SelectionLength == 0) Insert(""); Choose("文档"); });
            if ("内容块引用".Contains(query)) Add("内容块引用", "", () => { if (editor.SelectionLength == 0) Insert(""); Choose("内容块"); });
        }
        else
        {
            var results = mode == "查找"
                ? editor.Workspace.Search(query, false).Concat(editor.Workspace.Search(query, true)).Take(60)
                : editor.Workspace.Search(query, mode == "内容块")
                    .Where(item => mode != "移动" || item.Target.Document != editor.NoteId).Take(40);
            foreach (var item in results)
            {
                Add(item.Label, item.Context, () =>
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
            if (mode == "文档") Add("搜索内容块与待办", "", () =>
            {
                mode = "内容块";
                RefreshChoices();
                queryBox.Focus();
            }, keepOpen: true);
        }
        if (actions.Count == 0) choices.Children.Add(Ui.Text("没有匹配项", 13, "MutedBrush"));
        SelectChoice(0);
    }
}
