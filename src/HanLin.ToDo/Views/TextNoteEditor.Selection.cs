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
        Document.Changing += (_, _) =>
        {
            blockSelection = null;
            EndImageDrag();
        };
        Unloaded += (_, _) => EndImageDrag();
        LostKeyboardFocus += (_, _) => EndImageDrag();
        TextArea.LostMouseCapture += (_, _) =>
        {
            if (TextArea.IsMouseCaptured) return;
            EndImageDrag();
            if (press is { Below: true }) ResetPress();
        };
        TextArea.QueryCursor += (_, args) =>
        {
            if (imageDrag == null) return;
            args.Cursor = imageDrag.Layer == null ? Cursors.Hand : Cursors.SizeAll;
            args.Handled = true;
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || imageDrag == null) return;
            EndImageDrag();
            args.Handled = true;
        };
        PreviewMouseRightButtonDown += (_, _) => EndImageDrag();
        PreviewMouseLeftButtonDown += (_, args) =>
        {
            blockSelection = null;
            EndImageDrag();
            ResetPress();
            if (NoteTableCell.From(args.OriginalSource) != null) return;
            var point = args.GetPosition(TextArea.TextView);
            if (!new Rect(TextArea.TextView.RenderSize).Contains(point)) return;
            if (BeginImagePress(args, point) || BeginBottomPress(args)) return;
            if (args.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None) return;
            press = (point, false, ObjectAt(point));
            if (args.OriginalSource is not System.Windows.Controls.Image { Tag: TextNotePart } &&
                LinkAt(point) is { } link)
                pendingClick = (args.GetPosition(this), () => OpenLink(link.Symbol));
        };
        // Keep the native mouse capture and the actual insertion point at press.
        AddHandler(Mouse.MouseDownEvent, new MouseButtonEventHandler((_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left || press is not { Below: false }) return;
            dragAnchor = CaretOffset;
        }), handledEventsToo: true);
        PreviewMouseMove += (_, args) =>
        {
            if (imageDrag is { } drag)
            {
                ShowImageTarget(drag, args.GetPosition(TextArea.TextView));
                args.Handled = true;
            }
            else if (args.LeftButton == MouseButtonState.Pressed && UpdateDrag(args)) args.Handled = true;
        };
        PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (imageDrag != null)
            {
                EndImageDrag(args.GetPosition(TextArea.TextView));
                args.Handled = true;
                return;
            }
            if (press is { Below: true })
            {
                UpdateDrag(args);
                // Handling the preview suppresses the bubbling mouse-up. Resolve
                // the gesture while we still own capture and the press anchor.
                bool insert = !draggingText && !IsReadOnly && TextArea.IsMouseCaptured &&
                    IsBottomSpace(args.GetPosition(TextArea.TextView));
                ResetPress();
                args.Handled = true;
                if (TextArea.IsMouseCaptured) TextArea.ReleaseMouseCapture();
                if (insert) StartNextLine();
                return;
            }
            if (!UpdateDrag(args)) return;
            ResetPress();
            // Native mouse-up also extends to the nearest edge. Finish capture
            // here so it cannot collapse a whole link back to the anchor.
            args.Handled = true;
            TextArea.ReleaseMouseCapture();
        };
        AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler((_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left) return;
            var click = pendingClick;
            ResetPress();
            if (click != null && SelectionLength == 0) click.Value.Activate();
        }), handledEventsToo: true);
    }

    // The white band around the TextView belongs to the paper Grid. It must
    // participate in the same gesture without intercepting table or resize grips.
    internal void AttachPaper(FrameworkElement paper)
    {
        paper.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, paper)) BeginBottomPress(args);
        };
    }

    private bool BeginBottomPress(MouseButtonEventArgs args)
    {
        if (Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return false;
        var point = args.GetPosition(TextArea.TextView);
        if (!IsBottomSpace(point)) return false;
        bool extend = Keyboard.Modifiers == ModifierKeys.Shift;
        int anchor = extend ? (CaretOffset == SelectionStart ? SelectionStart + SelectionLength : SelectionStart) : TextLength;
        TextArea.Focus();
        SelectRange(anchor, TextLength);
        if (TextArea.CaptureMouse())
        {
            press = (point, true, null);
            dragAnchor = anchor;
            draggingText = extend;
        }
        args.Handled = true;
        return true;
    }

    private bool IsBottomSpace(Point point)
    {
        var view = TextArea.TextView;
        if (view.ActualHeight <= 0 || view.ActualWidth <= 0 ||
            point.X < -Margin.Left || point.X > ActualWidth + Margin.Right ||
            point.Y < 0 || point.Y > view.ActualHeight + Margin.Bottom) return false;
        return BelowDocument(new Point(0, Math.Min(point.Y, view.ActualHeight)));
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
        var position = new Point(Math.Clamp(point.X, 0, view.ActualWidth), Math.Clamp(point.Y, 0, view.ActualHeight)) + view.ScrollOffset;
        int end = view.GetPosition(position) is { } caret ? Document.GetOffset(caret.Location) : TextLength;
        if (start.Link is { } origin)
        {
            bool backward = hit?.Offset == origin.Offset ? point.X < start.Start.X : end <= origin.Offset;
            anchor = backward ? origin.EndOffset : origin.Offset;
        }
        if (hit is { } target)
            end = anchor <= target.Offset ? target.EndOffset : target.Offset;
        if (start.Below && IsBottomSpace(point)) end = TextLength;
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
        var last = view.VisualLines.LastOrDefault();
        if (last == null || last.LastDocumentLine.LineNumber != Document.LineCount)
            return false;
        // Use the visual line's bottom edge instead of the nearest character.
        // This remains stable for an empty final line and wrapped headings.
        double documentBottom = last.VisualTop + last.Height;
        return point.Y + view.ScrollOffset.Y >= documentBottom - 0.5;
    }

    private void StartNextLine()
    {
        TextArea.Focus();
        if (folds?.AllFoldings.Any(f => f.EndOffset == TextLength) == true) ExpandAll();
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
        ExpandFormulas(ref start, ref end);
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

    private void ExpandFormulas(ref int start, ref int end)
    {
        foreach (var formula in Markup.Formulas)
        {
            if (formula.Start >= end) break;
            if (formula.End <= start) continue;
            start = Math.Min(start, formula.Start);
            end = Math.Max(end, formula.End);
        }
    }

    internal void RestorePreviewSelection()
    {
        int start = SelectionStart, end = start + SelectionLength;
        if (start == end)
        {
            var link = Markup.Links.FirstOrDefault(item => item.Span.Start < start && item.Span.End >= start);
            if (link != null) Select(link.Span.End + 1, 0);
            else if (Markup.Formulas.FirstOrDefault(f => f.Start < start && f.End > start) is { } formula)
                Select(formula.End, 0);
            return;
        }
        bool backward = CaretOffset == start;
        ExpandLinks(ref start, ref end);
        ExpandFormulas(ref start, ref end);
        if (backward) SelectRange(end, start);
        else SelectRange(start, end);
    }

    internal void SelectBlockOrDocument()
    {
        var block = CurrentBlock;
        int end = SelectionStart + SelectionLength;
        int first = block.Start, last = block.End;
        if (block.Kind is BlockKind.List or BlockKind.Task or BlockKind.Heading or BlockKind.Quote)
            first += MarkdownEditorCore.Prefix.Match(Document.GetText(Document.GetLineByNumber(block.First))).Length;
        if (block.Kind == BlockKind.Code && block.Last >= block.First + 2 &&
            Markup.Fences.TryGetValue(block.First, out _) &&
            Markup.ForLine(Document.GetLineByNumber(block.Last)).Any(m => m.Style == "marker"))
        {
            first = Document.GetLineByNumber(block.First + 1).Offset;
            last = Document.GetLineByNumber(block.Last - 1).EndOffset;
        }
        bool spansBlock = SelectionLength > 0 && SelectionStart <= first && end >= last;
        if (block.Length == 0 || spansBlock || SelectionStart < block.Start || end > block.End)
            SelectAll();
        else Select(first, last - first);
    }

    internal NoteBlock SelectedBlocks()
    {
        if (SelectionLength == 0) return CurrentBlock;
        var first = Model.AtLine(Document.GetLineByOffset(SelectionStart).LineNumber);
        var last = Model.AtLine(Document.GetLineByOffset(SelectionStart + SelectionLength - 1).LineNumber);
        return first with { Last = last.Last, End = last.End };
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
        else if (current.Kind == BlockKind.Formula && !IsReadOnly)
            InsertFormula(true, new(current.Start, current.End));
        else Select(current.End, 0);
    }
}
