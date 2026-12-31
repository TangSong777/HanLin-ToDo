using System;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor
{
    private bool IsBlank(DocumentLine line) => line.Length == 0 ||
        char.IsWhiteSpace(Document.GetCharAt(line.Offset)) && Document.GetText(line).AsSpan().IsWhiteSpace();

    private bool StartsParagraph(DocumentLine line)
    {
        if (spacing.ParagraphGap == 0 || line.PreviousLine is not { } previous ||
            Model.Keys[line.LineNumber - 1].Continuation || IsBlank(previous) ||
            (line.Length > 0 || line.NextLine != null) && IsBlank(line))
            return false;

        // A numbered list can be plain text to the Markdown fast path.
        if (Markup.IsPlainText && line.Length > 0)
        {
            char first = Document.GetCharAt(line.Offset);
            if (!char.IsDigit(first) && !char.IsWhiteSpace(first)) return true;
        }
        var block = Model.AtLine(line.LineNumber);
        return block.First == line.LineNumber && block.Kind is BlockKind.Paragraph or BlockKind.Attachment;
    }

    // Add ascent to the first wrapped line only. The spacer has no document length,
    // no extra caret stop and no width, so wrapping and stored Markdown stay intact.
    private sealed class ParagraphStarts(TextNoteEditor owner) : VisualLineElementGenerator
    {
        public override int GetFirstInterestedOffset(int startOffset)
        {
            var line = CurrentContext.VisualLine.FirstDocumentLine;
            if (owner.SourceMode || startOffset != line.Offset) return -1;
            if (line.Length == 0 && owner.ContinuedHeading(line) != null) return startOffset;
            return owner.StartsParagraph(line) ? startOffset : -1;
        }

        public override VisualLineElement ConstructElement(int offset)
        {
            var line = CurrentContext.VisualLine.FirstDocumentLine;
            if (line.Length == 0 && owner.ContinuedHeading(line) is { } style)
            {
                var heading = owner.Heading(style);
                return new ParagraphStart(heading.Height, heading.Baseline);
            }
            var view = CurrentContext.TextView;
            double extra = owner.Typography.At(NoteTypography.Points(owner.spacing.ParagraphGap));
            return new ParagraphStart(view.DefaultLineHeight + extra, view.DefaultBaseline + extra);
        }
    }

    private sealed class ParagraphStart(double height, double baseline) : VisualLineElement(1, 0)
    {
        public override bool HandlesLineBorders => true;
        public override int GetVisualColumn(int relativeTextOffset) => VisualColumn + VisualLength;
        public override int GetNextCaretPosition(int visualColumn, LogicalDirection direction, CaretPositioningMode mode)
        {
            // A new, still empty paragraph must have exactly one stop, after the spacer.
            if (mode is not (CaretPositioningMode.Normal or CaretPositioningMode.EveryCodepoint)) return -1;
            int start = VisualColumn + VisualLength;
            bool crossesStart = direction == LogicalDirection.Forward ? visualColumn < start : visualColumn > start;
            return crossesStart ? start : -1;
        }

        public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context) =>
            new Leading(TextRunProperties, height, baseline);
    }

    private sealed class Leading(TextRunProperties properties, double height, double baseline) : TextEmbeddedObject
    {
        public override CharacterBufferReference CharacterBufferReference => default;
        public override int Length => 1;
        public override TextRunProperties Properties => properties;
        public override LineBreakCondition BreakBefore => LineBreakCondition.BreakRestrained;
        public override LineBreakCondition BreakAfter => LineBreakCondition.BreakRestrained;
        public override bool HasFixedSize => true;
        public override TextEmbeddedObjectMetrics Format(double remainingParagraphWidth) => new(0, height, baseline);
        public override Rect ComputeBoundingBox(bool rightToLeft, bool sideways) => Rect.Empty;
        public override void Draw(DrawingContext drawingContext, Point origin, bool rightToLeft, bool sideways) { }
    }
}
