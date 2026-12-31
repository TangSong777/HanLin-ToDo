using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;
using Markdig.Syntax.Inlines;

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor
{
    internal Guid NoteId { get; private set; }
    internal BlockDocument Model { get; private set; } = null!;
    internal NoteWorkspace Workspace { get; private set; } = null!;
    internal NoteMarkup LayoutModel => Markup;
    private Action<string?> report = null!;
    private FoldingManager? folds;

    internal void Connect(Guid id, BlockKey[]? keys, NoteWorkspace? workspace, Action<string?> notice, TextNotePart[][] content)
    {
        NoteId = id == default ? Guid.NewGuid() : id;
        Workspace = workspace ?? new NoteWorkspace();
        Model = new BlockDocument(Document, NoteId, keys, () => Markup, content);
        report = notice;
    }

    internal NoteBlock CurrentBlock
    {
        get
        {
            int line = Keyboard.FocusedElement is NoteTableCell cell && IsKeyboardFocusWithin && !cell.Line.IsDeleted
                ? cell.Line.LineNumber : Document.GetLineByOffset(CaretOffset).LineNumber;
            return Model.AtLine(line);
        }
    }

    internal void ExpandAll()
    {
        if (folds != null) folds.Clear();
    }

    internal void IndentList(bool outdent)
    {
        int first = Document.GetLineByOffset(SelectionStart).LineNumber;
        int last = Document.GetLineByOffset(SelectionStart + Math.Max(0, SelectionLength - 1)).LineNumber;
        var items = Model.Blocks.Where(b => b.Last >= first && b.First <= last &&
            b.Kind is BlockKind.List or BlockKind.Task).ToArray();
        using (Document.RunUpdate())
        {
            foreach (var block in items.Reverse())
            {
                if (!outdent) Document.Insert(block.Start, "  ");
                else if (block.Level > 0) Document.Remove(block.Start, Math.Min(2, block.Level));
            }
        }
    }

    internal void SetSectionFolded(NoteBlock block, bool collapsed)
    {
        if ((folds?.AllFoldings.Any(f => f.StartOffset == block.End) == true) != collapsed)
            ToggleSection(block);
    }

    internal void ToggleSection(NoteBlock block)
    {
        int last = Model.SectionEnd(block);
        if (last == block.Last) return;
        if (folds == null)
        {
            folds = FoldingManager.Install(TextArea);
            var margin = TextArea.LeftMargins.OfType<FoldingMargin>().FirstOrDefault();
            if (margin != null) margin.Visibility = Visibility.Collapsed;
        }
        var existing = folds.AllFoldings.FirstOrDefault(f => f.StartOffset == block.End);
        if (existing != null) folds.RemoveFolding(existing);
        else
        {
            Select(block.Start, 0);
            var section = folds.CreateFolding(block.End, Document.GetLineByNumber(last).EndOffset);
            section.Title = $"  ··· {last - block.Last} 行";
            section.IsFolded = true;
        }
    }

    internal void ScrollToBlock(NoteBlock block, bool highlight = false)
    {
        if (folds != null)
            foreach (var fold in folds.AllFoldings.Where(f => f.StartOffset < block.Start && f.EndOffset >= block.Start).ToArray())
                folds.RemoveFolding(fold);
        TextArea.Focus();
        Select(block.Start, highlight ? block.Length : 0);
        // Near the end AvalonEdit must measure a full viewport of preceding rows.
        // Otherwise its initial estimate omits paragraph gaps and can hide the target.
        var view = TextArea.TextView;
        if (view.DocumentHeight - view.GetVisualTopByDocumentLine(block.First) < view.ActualHeight / 2)
            ScrollTo(block.First, 1, VisualYPosition.LineBottom, view.ActualHeight, 0);
        else
            ScrollToLine(block.First);
    }

    internal void Follow(NoteTarget target)
    {
        if (Workspace.Resolve(target) is not { } result) report("原文已移除或暂时不可用。");
        else if (Workspace.Navigate?.Invoke(result.Target) != true)
            report(target.Task ? "请先完成当前待办的编辑。" : "暂时无法定位原文。");
        else report(null);
    }

    internal void CopyLink(string markdown)
    {
        try { Clipboard.SetText(markdown); }
        catch (System.Runtime.InteropServices.ExternalException) { report("剪贴板正忙"); }
    }

    private FrameworkElement ReferenceView(LinkInline link, NoteHeading? heading)
    {
        NoteTarget.TryParse(link.Url, out var target);
        string fallback = NoteLink.Label(link);
        return ReferenceView(target, link.Url!, fallback, Document.GetText(link.Span.Start, link.Span.Length), link.Span.Start, heading);
    }

    internal FrameworkElement ReferenceView(NoteTarget target, string url, string fallback, string source, int start = -1,
        NoteHeading? heading = null)
    {
        var result = Workspace.Resolve(target);
        bool embed = url.EndsWith("?embed", StringComparison.Ordinal);
        string label = url.EndsWith("?fixed", StringComparison.Ordinal) ? fallback : result?.Label ?? fallback;
        var text = Ui.Text(result == null ? label + "（失效）" : label, start < 0 ? Typography.Secondary : FontSize,
            result == null ? "MutedBrush" : "NoteLinkBrush");
        text.FontFamily = FontFamily;
        heading?.Apply(text);
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        var panel = new StackPanel { Children = { text } };
        if (embed && result != null)
        {
            // Only the target's plain text is expanded, even for cyclic references.
            var preview = Ui.Text(result.Preview, Typography.Secondary, "NoteTextBrush");
            preview.FontFamily = FontFamily;
            preview.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(preview);
        }
        var box = new Border { Child = panel, MaxWidth = Math.Max(60, TextArea.TextView.ActualWidth - 14),
            ToolTip = result == null ? "原文已移除" : Preview(result) };
        if (embed)
        {
            box.Padding = new Thickness(7, 5, 7, 5);
            box.BorderThickness = new Thickness(2, 0, 0, 0);
            box.SetResourceReference(Border.BackgroundProperty, "NoteInlineBrush");
            box.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        }
        if (start < 0)
        {
            box.Cursor = Cursors.Hand;
            box.PreviewMouseLeftButtonDown += (_, args) =>
            {
                if (Keyboard.Modifiers != ModifierKeys.Control) return;
                args.Handled = true;
                Follow(target);
            };
            return box;
        }
        if (!embed) TextBlock.SetBaselineOffset(box, heading?.Baseline ?? TextArea.TextView.DefaultBaseline);
        OnClick(box, () => Follow(target));
        box.ContextMenuOpening += (_, args) =>
        {
            args.Handled = true;
            var menu = new ContextMenu { Style = (Style)FindResource("SoftMenu"), PlacementTarget = box,
                Placement = PlacementMode.MousePoint };
            var version = Document.Version;
            void Replace(string replacement)
            {
                if (version == Document.Version) ReplaceLink(start, source, replacement);
            }
            void Add(string title, string icon, Action action) => menu.Items.Add(Ui.MenuEntry(title, icon, action));
            Add("打开原文", "open", () => Follow(target));
            Add("复制引用", "copy", () => CopyLink(source));
            if (!IsReadOnly)
            {
                Add("编辑显示文字", "pencil", () =>
                {
                    if (ConfirmDialog.EditLinkLabel(label) is { } name) Replace(target.Markdown(name, "?fixed"));
                });
                Add("恢复动态显示", "refresh", () => Replace(target.Markdown(result?.Label ?? fallback)));
                if (!embed) Add("嵌入原文", "embed", () => Replace(target.Markdown(label, "?embed")));
                Add("取消引用并保留文字", "unlink", () => Replace(label));
                Add("移除引用", "trash", () => Replace(""));
            }
            menu.IsOpen = true;
        };
        return box;
    }

    internal static TextBlock Preview(NoteResult result)
    {
        var tip = Ui.Text(result.Context + "\n" + result.Preview, 13, "NoteTextBrush");
        tip.MaxWidth = 330;
        tip.MaxHeight = 230;
        tip.TextWrapping = TextWrapping.Wrap;
        return tip;
    }
}
