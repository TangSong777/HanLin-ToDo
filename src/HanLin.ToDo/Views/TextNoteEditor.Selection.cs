using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor
{
    private (Point Start, Action Activate)? pendingClick;
    private (Point Start, bool Below, ObjectRange? Link)? press;
    private bool draggingText;
    private int dragAnchor;
    private (NoteBlock Anchor, NoteBlock Current)? blockSelection;
    private readonly record struct ObjectRange(int Offset, int Length)
    {
        internal int EndOffset => Offset + Length;
    }

    private void SetupSelection()
    {
        TextArea.SelectionChanged += (_, _) => blockSelection = null;
        Document.Changing += (_, _) => blockSelection = null;
        PreviewMouseLeftButtonDown += (_, args) =>
        {
            blockSelection = null;
            ResetPress();
            if (NoteTableCell.From(args.OriginalSource) != null || Keyboard.Modifiers != ModifierKeys.None) return;
            var point = args.GetPosition(TextArea.TextView);
            if (!new Rect(TextArea.TextView.RenderSize).Contains(point)) return;
            bool below = BelowDocument(point);
            if (!below && args.ClickCount != 1) return;
            press = (point, below, ObjectAt(point));
            if (!below && LinkAt(point) is { } link)
                pendingClick = (args.GetPosition(this), () => OpenLink(link.Symbol));
        };
        // Keep the native mouse capture and the actual insertion point at press.
        AddHandler(Mouse.MouseDownEvent, new MouseButtonEventHandler((_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left || press == null) return;
            if (press.Value.Below) Select(TextLength, 0);
            dragAnchor = CaretOffset;
        }), handledEventsToo: true);
        PreviewMouseMove += (_, args) =>
        {
            if (args.LeftButton == MouseButtonState.Pressed && UpdateDrag(args))
                args.Handled = true;
        };
        PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (!UpdateDrag(args) && press is not { Below: true }) return;
            // Native mouse-up also extends to the nearest edge. Finish capture
            // here so it cannot collapse a whole link back to the anchor.
            args.Handled = true;
            TextArea.ReleaseMouseCapture();
        };
        AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler((_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left) return;
            var click = pendingClick;
            bool nextLine = !draggingText && press is { Below: true } && !IsReadOnly &&
                BelowDocument(args.GetPosition(TextArea.TextView));
            ResetPress();
            if (nextLine) StartNextLine();
            else if (click != null && SelectionLength == 0) click.Value.Activate();
        }), handledEventsToo: true);
    }

    private void ResetPress()
    {
        press = null;
        pendingClick = null;
        draggingText = false;
    }

    private ObjectRange? ObjectAt(Point point)
    {
        var view = TextArea.TextView;
        if (!view.VisualLinesValid || !new Rect(view.RenderSize).Contains(point) ||
            view.GetVisualLineFromVisualTop(point.Y + view.ScrollOffset.Y) is not { } line) return null;
        foreach (var item in line.Elements.OfType<InlineObjectElement>())
        {
            if (item.Element is not FrameworkElement element || element.Cursor != Cursors.Hand ||
                !new Rect(element.RenderSize).Contains(view.TranslatePoint(point, element))) continue;
            return new ObjectRange(line.FirstDocumentLine.Offset + item.RelativeTextOffset, item.DocumentLength);
        }
        return null;
    }

    private bool UpdateDrag(MouseEventArgs args)
    {
        if (pendingClick is { } click && IsDrag(click.Start, args.GetPosition(this))) pendingClick = null;
        if (press is not { } start || !TextArea.IsMouseCaptured) return false;
        var view = TextArea.TextView;
        var point = args.GetPosition(view);
        draggingText |= IsDrag(start.Start, point);
        if (!draggingText) return start.Below;
        pendingClick = null;
        view.EnsureVisualLines();
        var hit = ObjectAt(point);
        if (hit == null && start.Link == null && !start.Below) return false;

        // Resolve both endpoints before AvalonEdit rounds the pointer to the
        // nearest edge and invalidates the inline object's visual line.
        int anchor = dragAnchor;
        var position = new Point(point.X, Math.Clamp(point.Y, 0, view.ActualHeight)) + view.ScrollOffset;
        int end = view.GetPosition(position) is { } caret ? Document.GetOffset(caret.Location) : TextLength;
        if (start.Link is { } origin)
        {
            bool backward = hit?.Offset == origin.Offset ? point.X < start.Start.X : end <= origin.Offset;
            anchor = backward ? origin.EndOffset : origin.Offset;
        }
        if (hit is { } target)
            end = anchor <= target.Offset ? target.EndOffset : target.Offset;
        if (start.Below && BelowDocument(point)) end = TextLength;
        if (CaretOffset != end || SelectionStart != Math.Min(anchor, end) || SelectionLength != Math.Abs(end - anchor))
        {
            SelectRange(anchor, end);
            TextArea.Caret.DesiredXPos = double.NaN;
            TextArea.Caret.BringCaretToView();
        }
        return true;
    }

    internal void SelectRange(int anchor, int end)
    {
        CaretOffset = end;
        TextArea.Selection = Selection.Create(TextArea, anchor, end);
    }

    internal void OnClick(FrameworkElement element, Action action)
    {
        element.Cursor = Cursors.Hand;
        element.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount == 1 && Keyboard.Modifiers == ModifierKeys.None)
                pendingClick = (args.GetPosition(this), action);
        };
    }

    private static bool IsDrag(Point start, Point current) =>
        Math.Abs(current.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance ||
        Math.Abs(current.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    internal bool BelowDocument(Point point)
    {
        var view = TextArea.TextView;
        if (!new Rect(view.RenderSize).Contains(point)) return false;
        view.EnsureVisualLines();
        return view.VisualLines.LastOrDefault() is { } last &&
            last.LastDocumentLine.LineNumber == Document.LineCount &&
            point.Y + view.ScrollOffset.Y >= last.VisualTop + last.Height;
    }

    private void StartNextLine()
    {
        TextArea.Focus();
        var end = Document.GetLineByNumber(Document.LineCount);
        if (end.Length > 0)
            Document.Insert(TextLength, TextUtilities.GetNewLineFromDocument(Document, end.LineNumber));
        Select(TextLength, 0);
        TextArea.Caret.DesiredXPos = double.NaN;
        TextArea.Caret.BringCaretToView();
    }

    internal NoteMarkup.EditRange SelectedRange()
    {
        int start = SelectionStart, end = start + SelectionLength;
        if (SourceMode || start == end) return new(start, end);
        ExpandLinks(ref start, ref end);
        return Markup.CompleteSelection(Document, start, end);
    }

    // A selection from source mode can have endpoints inside a rendered link.
    private void ExpandLinks(ref int start, ref int end)
    {
        foreach (var link in Markup.Links)
        {
            if (link.Span.Start >= end) break;
            if (link.Span.End < start) continue;
            start = Math.Min(start, link.Span.Start);
            end = Math.Max(end, link.Span.End + 1);
        }
    }

    internal void RestorePreviewSelection()
    {
        int start = SelectionStart, end = start + SelectionLength;
        if (start == end)
        {
            var link = Markup.Links.FirstOrDefault(item => item.Span.Start < start && item.Span.End >= start);
            if (link != null) Select(link.Span.End + 1, 0);
            return;
        }
        bool backward = CaretOffset == start;
        ExpandLinks(ref start, ref end);
        if (backward) SelectRange(end, start);
        else SelectRange(start, end);
    }

    internal void SelectBlockOrDocument()
    {
        var block = CurrentBlock;
        int end = SelectionStart + SelectionLength;
        bool spansBlock = SelectionStart <= block.Start && end >= block.End;
        if (block.Length == 0 || spansBlock || SelectionStart < block.Start || end > block.End)
            SelectAll();
        else Select(block.Start, block.Length);
    }

    internal void SelectBlocks(NoteBlock anchor, NoteBlock current)
    {
        if (current.Start < anchor.Start) SelectRange(anchor.End, current.Start);
        else SelectRange(anchor.Start, current.End);
        blockSelection = (anchor, current);
        TextArea.Caret.BringCaretToView();
    }

    internal bool HandleBlockSelection(Key key, ModifierKeys mods)
    {
        if (mods == ModifierKeys.None && key == Key.Escape)
        {
            if (blockSelection is { } selected) LeaveBlockSelection(selected.Current);
            else
            {
                int first = Document.GetLineByOffset(SelectionStart).LineNumber;
                int last = Document.GetLineByOffset(SelectionStart + Math.Max(0, SelectionLength - 1)).LineNumber;
                SelectBlocks(Model.AtLine(first), Model.AtLine(last));
            }
            return true;
        }
        if (blockSelection is not { } blocks) return false;
        if (mods is ModifierKeys.None or ModifierKeys.Shift && key is Key.Up or Key.Down)
        {
            int number = key == Key.Up ? blocks.Current.First - 1 : blocks.Current.Last + 1;
            if (number >= 1 && number <= Document.LineCount)
            {
                var next = Model.AtLine(number);
                SelectBlocks(mods == ModifierKeys.Shift ? blocks.Anchor : next, next);
            }
            return true;
        }
        if (mods != ModifierKeys.None || IsReadOnly) return false;
        if (key == Key.Enter)
        {
            LeaveBlockSelection(blocks.Current);
            return true;
        }
        if (key is not (Key.Back or Key.Delete)) return false;
        var firstBlock = blocks.Anchor.First <= blocks.Current.First ? blocks.Anchor : blocks.Current;
        var lastBlock = firstBlock == blocks.Anchor ? blocks.Current : blocks.Anchor;
        blockSelection = null;
        Model.Remove(firstBlock with { Last = lastBlock.Last, End = lastBlock.End });
        int line = Math.Clamp(key == Key.Back ? firstBlock.First - 1 : firstBlock.First, 1, Document.LineCount);
        var remaining = Model.AtLine(line);
        Select(key == Key.Back ? remaining.End : remaining.Start, 0);
        TextArea.Caret.BringCaretToView();
        return true;
    }

    private void LeaveBlockSelection(NoteBlock current)
    {
        blockSelection = null;
        if (current.Kind == BlockKind.Table) EnterTable(current.Start);
        else Select(current.End, 0);
    }
}
