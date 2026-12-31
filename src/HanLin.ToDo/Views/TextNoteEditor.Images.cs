using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor
{
    // Capture the editor, not the image. Scrolling can discard the visual line
    // that hosted it, while its source range stays valid until the next edit.
    private sealed class ImageDrag(Point start, ObjectRange range, NoteBlock block, bool wholeBlock, ImageSource source)
    {
        internal Point Start { get; } = start;
        internal ObjectRange Range { get; } = range;
        internal NoteBlock Block { get; } = block;
        internal bool WholeBlock { get; } = wholeBlock;
        internal Image Preview { get; } = new()
        {
            Source = source, Width = 68, Height = 48, Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly, Opacity = 0.78
        };
        internal Border Guide { get; } = new() { CornerRadius = new CornerRadius(1) };
        internal Canvas? Layer { get; set; }
        internal TimeSpan LastFrame { get; set; }
    }

    // A positive line number means a gap before that source row, including
    // LineCount + 1 at the end. An inline target instead uses a text offset.
    private readonly record struct ImageTarget(int BeforeLine, int Offset, Rect Guide);
    private ImageDrag? imageDrag;

    // A file preview may be inside a placeholder border. Match the rendered
    // instance so identical photos and wrapped lines cannot swap source ranges.
    private ObjectRange? ImageRange(Image image)
    {
        var view = TextArea.TextView;
        view.EnsureVisualLines();
        foreach (var line in view.VisualLines)
        {
            foreach (var item in line.Elements.OfType<InlineObjectElement>())
            {
                if (item.Element == image || item.Element.IsAncestorOf(image))
                    return new ObjectRange(line.FirstDocumentLine.Offset + item.RelativeTextOffset, item.DocumentLength);
            }
        }
        return null;
    }

    private bool BeginImagePress(MouseButtonEventArgs args, Point point)
    {
        if (args.OriginalSource is not Image { Tag: TextNotePart, Source: { } source } image ||
            args.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None || IsReadOnly || SourceMode ||
            Model == null || ImageRange(image) is not { } range) return false;

        var version = Document.Version;
        TextArea.Focus();
        args.Handled = true;
        if (Document.Version != version) return true;
        var block = Model.AtLine(Document.GetLineByOffset(range.Offset).LineNumber);
        bool whole = block.First == block.Last &&
            string.IsNullOrWhiteSpace(Document.GetText(block.Start, range.Offset - block.Start)) &&
            string.IsNullOrWhiteSpace(Document.GetText(range.EndOffset, block.End - range.EndOffset));
        imageDrag = new ImageDrag(point, range, block, whole, source);
        if (!TextArea.CaptureMouse()) imageDrag = null;
        return true;
    }

    private void ShowImageTarget(ImageDrag drag, Point point)
    {
        if (drag.Layer == null)
        {
            if (!IsDrag(drag.Start, point) || Parent is not Grid paper) return;
            drag.Guide.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            drag.Layer = new Canvas
            {
                IsHitTestVisible = false, ClipToBounds = true,
                Children = { drag.Preview, drag.Guide }
            };
            paper.Children.Add(drag.Layer);
            CompositionTarget.Rendering += ScrollImageDrag;
            Mouse.UpdateCursor();
        }

        var view = TextArea.TextView;
        var origin = view.TranslatePoint(new Point(), drag.Layer);
        double x = point.X + 12;
        if (x + drag.Preview.Width > view.ActualWidth) x = point.X - drag.Preview.Width - 12;
        Canvas.SetLeft(drag.Preview, origin.X + Math.Max(0, x));
        Canvas.SetTop(drag.Preview, origin.Y + (point.Y + 64 > view.ActualHeight ? point.Y - 58 : point.Y + 10));
        if (FindImageTarget(drag, point) is not { } target)
        {
            drag.Guide.Visibility = Visibility.Collapsed;
            return;
        }
        var guide = target.Guide;
        drag.Guide.Visibility = Visibility.Visible;
        drag.Guide.Width = guide.Width;
        drag.Guide.Height = guide.Height;
        Canvas.SetLeft(drag.Guide, origin.X + guide.Left);
        Canvas.SetTop(drag.Guide, origin.Y + guide.Top);
    }

    private ImageTarget? FindImageTarget(ImageDrag drag, Point point)
    {
        var view = TextArea.TextView;
        if (IsReadOnly || SourceMode || !new Rect(view.RenderSize).Contains(point)) return null;
        view.EnsureVisualLines();
        double y = point.Y + view.ScrollOffset.Y;
        bool below = BelowDocument(point);
        var line = below ? view.VisualLines.LastOrDefault() : view.GetVisualLineFromVisualTop(y);
        if (line == null) return null;
        var block = Model.AtLine(line.FirstDocumentLine.LineNumber);

        // Let AvalonEdit resolve wrapped text, hidden Markdown and atomic objects.
        // Tables, fenced code and display equations are always moved around as units.
        if (!drag.WholeBlock && !below && line.FirstDocumentLine == line.LastDocumentLine &&
            block.Kind is not (BlockKind.Table or BlockKind.Code or BlockKind.Formula or BlockKind.Divider) &&
            view.GetPosition(point + view.ScrollOffset) is { } pos)
        {
            int offset = Document.GetOffset(pos.Location);
            if ((offset >= drag.Range.Offset && offset <= drag.Range.EndOffset) || IsCodeAt(offset)) return null;
            var caret = view.GetVisualPosition(pos, VisualYPosition.TextTop) - view.ScrollOffset;
            return new ImageTarget(0, offset, new Rect(caret.X, caret.Y, 2, view.DefaultLineHeight));
        }

        double top = view.GetVisualTopByDocumentLine(block.First);
        int last = Math.Max(block.Last, line.LastDocumentLine.LineNumber);
        double bottom = last == Document.LineCount ? view.DocumentHeight : view.GetVisualTopByDocumentLine(last + 1);
        bool after = below || y >= (top + bottom) / 2;
        if (after && block.Kind == BlockKind.Code && last == Document.LineCount &&
            Markup.Fences.ContainsKey(block.First) && (last == block.First ||
            !Markup.ForLine(Document.GetLineByNumber(last)).Any(m => m.Style == "marker"))) return null;
        int before = after ? last + 1 : block.First;
        if (drag.WholeBlock && before >= drag.Block.First && before <= drag.Block.Last + 1) return null;
        double edge = (after ? bottom : top) - view.ScrollOffset.Y;
        return new ImageTarget(before, 0, new Rect(0, Math.Clamp(edge - 1, 0, Math.Max(0, view.ActualHeight - 2)),
            view.ActualWidth, 2));
    }

    private void ScrollImageDrag(object? sender, EventArgs args)
    {
        if (imageDrag is not { } drag || args is not RenderingEventArgs frame) return;
        if (IsReadOnly || !IsVisible || !TextArea.IsMouseCaptured)
        {
            EndImageDrag();
            return;
        }
        var view = TextArea.TextView;
        var point = Mouse.GetPosition(view);
        double elapsed = Math.Clamp((frame.RenderingTime - drag.LastFrame).TotalSeconds, 0, 0.05);
        drag.LastFrame = frame.RenderingTime;
        if (!new Rect(view.RenderSize).Contains(point)) return;
        double edge = Math.Min(28, view.ActualHeight / 3);
        double speed = Math.Min(0, point.Y - edge) + Math.Max(0, point.Y - view.ActualHeight + edge);
        if (speed == 0) return;
        var scroll = (IScrollInfo)view;
        double offset = Math.Clamp(scroll.VerticalOffset + speed * 20 * elapsed, 0,
            Math.Max(0, scroll.ExtentHeight - scroll.ViewportHeight));
        if (Math.Abs(offset - scroll.VerticalOffset) < 0.01) return;
        scroll.SetVerticalOffset(offset);
        ShowImageTarget(drag, point);
    }

    private void EndImageDrag(Point? drop = null)
    {
        if (imageDrag is not { } drag) return;
        imageDrag = null;
        CompositionTarget.Rendering -= ScrollImageDrag;
        if (drag.Layer?.Parent is Grid paper) paper.Children.Remove(drag.Layer);
        if (TextArea.IsMouseCaptured) TextArea.ReleaseMouseCapture();
        if (drop is not { } point || (drag.Layer == null && !IsDrag(drag.Start, point)) ||
            FindImageTarget(drag, point) is not { } target) return;

        ExpandAll();
        if (drag.WholeBlock)
        {
            int neighbor = target.BeforeLine > drag.Block.Last ? target.BeforeLine - 1 : target.BeforeLine;
            Model.Move(drag.Block, Model.AtLine(neighbor));
            if (Model.Find(drag.Block.Id) is { } moved) Select(moved.End, 0);
        }
        else
        {
            var range = drag.Range;
            string text = Document.GetText(range.Offset, range.Length);
            int at = target.Offset;
            using (Document.RunUpdate())
            {
                Document.Remove(range.Offset, range.Length);
                if (target.BeforeLine > 0)
                {
                    bool append = target.BeforeLine > Document.LineCount;
                    int row = Math.Min(target.BeforeLine, Document.LineCount);
                    string newline = TextUtilities.GetNewLineFromDocument(Document, row);
                    at = append ? TextLength : Document.GetLineByNumber(row).Offset;
                    Document.Insert(at, append ? newline + text : text + newline);
                    if (append) at += newline.Length;
                }
                else
                {
                    if (at > range.Offset) at -= range.Length;
                    Document.Insert(at, text);
                }
            }
            Select(at + text.Length, 0);
        }
        TextArea.Caret.BringCaretToView();
    }
}
