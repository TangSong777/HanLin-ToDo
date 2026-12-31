using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor
{
    private readonly List<(string Open, string Close)> pendingStyle = [];
    internal event Action? FormatChanged;

    internal bool CancelTypingStyle()
    {
        if (pendingStyle.Count == 0) return false;
        pendingStyle.Clear();
        FormatChanged?.Invoke();
        return true;
    }

    internal bool HasTypingStyle(string prefix) => pendingStyle.Any(style => style.Open == prefix);

    internal void ReplaceRange(NoteMarkup.EditRange range, string text)
    {
        if (IsReadOnly || range.Start < 0 || range.End > TextLength || range.Start > range.End) return;
        Document.Replace(range.Start, range.End - range.Start, range.Close + text + range.Open);
        Select(range.Start + range.Close.Length + text.Length, 0);
        TextArea.Caret.DesiredXPos = double.NaN;
        TextArea.Caret.BringCaretToView();
    }

    internal bool InsertStyledText(string text)
    {
        if (IsReadOnly || SourceMode || pendingStyle.Count == 0 || text.Length == 0) return false;
        string left = string.Concat(pendingStyle.Select(s => s.Open));
        string right = string.Concat(pendingStyle.AsEnumerable().Reverse().Select(s => s.Close));
        CancelTypingStyle();
        int start = CaretOffset;
        Document.Insert(start, left + text + right);
        Select(start + left.Length + text.Length, 0);
        TextArea.Caret.BringCaretToView();
        return true;
    }

    private bool IsCodeAt(int offset) => Markup.ForLine(Document.GetLineByOffset(offset))
        .Any(item => item.Style == "code" && item.Start < offset && offset < item.End);

    internal void ToggleInline(string left, string right)
    {
        if (IsReadOnly) return;
        int start = SelectionStart, end = start + SelectionLength;
        bool backwards = CaretOffset == start;
        var doc = Document;
        if (start == end)
        {
            if (!CanFormat(doc.GetLineByOffset(start))) return;
            if (SourceMode)
            {
                doc.Insert(start, left + right);
                Select(start + left.Length, 0);
            }
            else
            {
                // Empty paired markers can parse as a thematic break. Defer
                // creating them until there is an actual character or IME commit.
                foreach (var span in Markup.Formatting.Reverse())
                {
                    if (span.TextEnd != start || span.TextStart - span.Start != left.Length ||
                        doc.GetText(span.Start, left.Length) != left) continue;
                    Select(span.End, 0);
                    return;
                }
                if (IsCodeAt(start)) return;
                if (!pendingStyle.Remove((left, right)))
                {
                    if (left == "`" || HasTypingStyle("`")) pendingStyle.Clear();
                    pendingStyle.Add((left, right));
                }
                FormatChanged?.Invoke();
            }
            TextArea.Focus();
            return;
        }
        bool bold = left == "**" && right == "**";
        if (bold || !SourceMode)
        {
            ExpandLinks(ref start, ref end);
            ExpandFormulas(ref start, ref end);
            if (left != "`" && (IsCodeAt(start) || IsCodeAt(end))) return;
        }
        if (bold)
        {
            if (NoteBold.Toggle(doc, Markup, start, end, CanFormat) is { } selection)
            {
                SelectRange(backwards ? selection.End : selection.Start, backwards ? selection.Start : selection.End);
                TextArea.Focus();
            }
            return;
        }
        if (!SourceMode)
        {
            if (Markup.Formulas.Any(f => f.Start < end && f.End > start)) return;
            if (TryEditInlineBoundary(start, end, left, right, backwards)) return;
        }
        // Work on the content of each line, leaving list indentation and block syntax intact.
        var spans = new List<(int Start, int End, bool Wrapped)>();
        for (var line = doc.GetLineByOffset(start); line != null && line.Offset < end; line = line.NextLine)
        {
            if (!CanFormat(line)) continue;
            string value = doc.GetText(line);
            int prefix = MarkdownEditorCore.Prefix.Match(value).Length;
            int a = Math.Max(start, line.Offset + prefix);
            int b = Math.Min(end, line.EndOffset);
            while (a < b && char.IsWhiteSpace(doc.GetCharAt(a))) a++;
            while (b > a && char.IsWhiteSpace(doc.GetCharAt(b - 1))) b--;
            if (a >= b) continue;
            bool At(int offset, string marker) => offset >= line.Offset && offset + marker.Length <= line.EndOffset &&
                doc.GetText(offset, marker.Length) == marker;
            bool startsInside = At(a - left.Length, left);
            bool endsInside = At(b, right);
            bool includesLeft = !startsInside && At(a, left) && !(left == "*" && At(a, "**"));
            bool includesRight = !endsInside && At(b - right.Length, right) && !(left == "*" && At(b - 2, "**"));
            if (includesLeft && (endsInside || includesRight)) a += left.Length;
            if (includesRight && (startsInside || includesLeft)) b -= right.Length;
            if (a >= b) continue;
            bool wrapped = At(a - left.Length, left) && At(b, right);
            if (left == "*" && At(a - 2, "**") && At(b, "**") && !At(a - 3, "***"))
                wrapped = false;
            spans.Add((a, b, wrapped));
        }
        if (spans.Count == 0) return;
        bool remove = spans.All(span => span.Wrapped);
        int first = spans[0].Start, last = spans[^1].End;
        using (doc.RunUpdate())
        {
            foreach (var span in spans.AsEnumerable().Reverse())
            {
                if (!remove && span.Wrapped) continue;
                int sign = remove ? -1 : 1;
                if (remove)
                {
                    doc.Remove(span.End, right.Length);
                    doc.Remove(span.Start - left.Length, left.Length);
                }
                else
                {
                    doc.Insert(span.End, right);
                    doc.Insert(span.Start, left);
                }
                if (span == spans[0]) first += sign * left.Length;
                last += sign * (left.Length + (span == spans[^1] ? 0 : right.Length));
            }
        }
        if (backwards) SelectRange(last, first);
        else SelectRange(first, last);
        TextArea.Focus();
    }


    // Editing just the edge or middle of an existing run should not create
    // adjacent empty tags. Reuse the two outside markers and map both endpoints.
    private bool TryEditInlineBoundary(int start, int end, string left, string right, bool backwards)
    {
        if (Document.GetLineByOffset(start) != Document.GetLineByOffset(end)) return false;
        bool prev = false, next = false;
        foreach (var span in Markup.Formatting.Reverse())
        {
            if (span.TextStart - span.Start != left.Length || span.End - span.TextEnd != right.Length ||
                Document.GetText(span.Start, left.Length) != left || Document.GetText(span.TextEnd, right.Length) != right)
                continue;
            if (span.End == start) prev = true;
            if (span.Start == end) next = true;
            if (span.TextStart <= start && span.TextEnd >= end)
            {
                bool atLeft = start == span.TextStart, atRight = end == span.TextEnd;
                using (Document.RunUpdate())
                {
                    if (atRight) Document.Remove(end, right.Length);
                    else Document.Insert(end, left);
                    if (atLeft) Document.Remove(span.Start, left.Length);
                    else Document.Insert(start, right);
                }
                return Finish(atLeft ? -left.Length : right.Length);
            }
        }
        if (!prev && !next) return false;
        using (Document.RunUpdate())
        {
            if (next) Document.Remove(end, left.Length);
            else Document.Insert(end, right);
            if (prev) Document.Remove(start - right.Length, right.Length);
            else Document.Insert(start, left);
        }
        return Finish(prev ? -right.Length : left.Length);

        bool Finish(int delta)
        {
            SelectRange((backwards ? end : start) + delta, (backwards ? start : end) + delta);
            TextArea.Focus();
            return true;
        }
    }

    internal bool FormatActive(string style, string marker)
    {
        if (SourceMode || (IsKeyboardFocusWithin && Keyboard.FocusedElement is NoteTableCell)) return false;
        if (HasTypingStyle(marker)) return true;
        int start = SelectionStart, end = start + SelectionLength;
        if (Document.IsInUpdate) return false;
        return Markup.ForLine(Document.GetLineByOffset(start))
            .Any(m => m.Style == style && m.Start < start && m.End > end);
    }

    internal bool ClearInline()
    {
        if (IsReadOnly || SourceMode) return false;
        CancelTypingStyle();
        int start = SelectionStart, end = start + SelectionLength;
        if (start == end) { start = CurrentBlock.Start; end = CurrentBlock.End; }
        var edits = new List<(int Start, int Length)>();
        foreach (var span in Markup.Formatting)
        {
            if (start > span.TextStart || end < span.TextEnd ||
                Markup.Links.Any(l => l.Span.Start == span.Start) ||
                Document.GetCharAt(span.Start) is '[' or '!' ||
                Markup.Tables.ContainsKey(Document.GetLineByOffset(span.Start).LineNumber)) continue;
            edits.Add((span.Start, span.TextStart - span.Start));
            edits.Add((span.TextEnd, span.End - span.TextEnd));
        }
        using (Document.RunUpdate())
            foreach (var edit in edits.OrderByDescending(e => e.Start)) Document.Remove(edit.Start, edit.Length);
        return true;
    }

    internal bool DeleteObject(bool backward)
    {
        if (SelectionLength != 0 || IsReadOnly || SourceMode) return false;
        int at = CaretOffset;
        int pos = at;
        // Skip zero-width delimiters in either direction, including nested ones.
        // When the caret is already *inside* the closing marker it should still
        // delete a grapheme, not the first UTF-16 code unit of a Markdown token.
        bool edge = false;
        var spans = Markup.Formatting;
        for (;;)
        {
            int last = pos;
            foreach (var span in spans)
            {
                if (backward ? pos == span.TextEnd : pos == span.TextStart) edge = true;
                if (backward ? pos == span.End : pos == span.Start)
                {
                    if (Markup.Links.Any(l => l.Span.Start == span.Start))
                    {
                        ReplaceRange(new(span.Start, span.End), "");
                        return true;
                    }
                    pos = backward ? span.TextEnd : span.TextStart;
                }
                else if (backward ? pos == span.TextStart : pos == span.TextEnd)
                    pos = backward ? span.Start : span.End;
                if (pos != last) break;
            }
            if (last == pos) break;
        }
        foreach (var formula in Markup.Formulas)
        {
            if (backward ? (pos <= formula.Start || pos > formula.End) : (pos < formula.Start || pos >= formula.End)) continue;
            ReplaceRange(new(formula.Start, formula.End), "");
            return true;
        }
        var line = Document.GetLineByOffset(pos);
        if (backward ? pos == line.Offset : pos == line.EndOffset)
        {
            if (pos == at) return false;
            Select(pos, 0);
            if (backward && BackIntoTable()) return true;
            if (backward ? line.PreviousLine == null : line.NextLine == null) return true;
            if (backward)
                ReplaceRange(new(line.PreviousLine!.EndOffset, pos), "");
            else if (Markup.Tables.ContainsKey(line.NextLine!.LineNumber))
                EnterTable(line.NextLine.Offset);
            else ReplaceRange(new(pos, line.NextLine.Offset), "");
            return true;
        }
        int index = pos - line.Offset;
        int next;
        if (backward)
        {
            if (at != pos && ClearBlockPrefix(pos)) return true;
            var ch = Document.GetCharAt(pos - 1);
            if (!edge && at == pos && (ch < 0x300 || ch is >= '\u3400' and <= '\u9fff')) return false;
            next = line.Offset + StringInfo.ParseCombiningCharacters(Document.GetText(line.Offset, index))[^1];
        }
        else
        {
            var text = Document.GetText(pos, line.EndOffset - pos);
            int length = StringInfo.GetNextTextElementLength(text);
            if (!edge && at == pos && length == 1) return false;
            next = pos + length;
        }
        // Plain single characters use AvalonEdit's native undo grouping.
        if (at == pos && !edge && Math.Abs(next - pos) == 1) return false;
        SelectRange(pos, next);
        ReplaceRange(SelectedRange(), "");
        return true;
    }

    internal bool EnterParagraph()
    {
        if (IsReadOnly || SourceMode) return false;
        var line = Document.GetLineByOffset(CaretOffset);
        var newline = TextUtilities.GetNewLineFromDocument(Document, line.LineNumber);
        if (SelectionLength > 0)
        {
            var range = SelectedRange();
            ReplaceRange(range, newline);
            return true;
        }
        if (CaretOffset == line.EndOffset)
        {
            var text = Document.GetText(line);
            if (text is "$$" or "￥￥" or "¥¥" or @"\[" && !Markup.IsCodeLine(line.LineNumber))
            {
                InsertFormula(true, new(line.Offset, line.EndOffset));
                return true;
            }
            if (Markup.Fences.TryGetValue(line.LineNumber, out int end) && end == line.LineNumber &&
                Regex.Match(text, @"^ {0,3}(?<fence>`{3,}|~{3,})[^`]*$") is { Success: true } opening)
            {
                Document.Insert(line.EndOffset, newline + newline + opening.Groups["fence"].Value);
                Select(Document.GetLineByNumber(line.LineNumber + 1).Offset, 0);
                TextArea.Caret.BringCaretToView();
                return true;
            }
            if (Markup.Headings.ContainsKey(line.LineNumber) &&
                MarkdownEditorCore.Prefix.Match(text) is { Success: true } p && p.Length == text.Length)
            {
                ReplaceRange(new(line.Offset, line.EndOffset), "");
                return true;
            }
        }
        if (!CanFormat(line)) return false;
        int at = CaretOffset;
        // At the last visible character leave all closing delimiters behind.
        foreach (var span in Markup.Formatting.Reverse())
            if (span.TextEnd == at) at = span.End;
        if (at != CaretOffset) Select(at, 0);
        if (ContinueList()) return true;
        if (!Markup.Formatting.Any(s => s.TextStart < at && s.TextEnd > at)) return false;
        SplitFormatted(at, newline);
        return true;
    }

    private void SplitFormatted(int at, string separator)
    {
        string close = "", open = "";
        foreach (var span in Markup.Formatting)
        {
            if (span.TextStart >= at || span.TextEnd <= at || Document.GetCharAt(span.Start) is '[' or '!') continue;
            close = Document.GetText(span.TextEnd, span.End - span.TextEnd) + close;
            open += Document.GetText(span.Start, span.TextStart - span.Start);
        }
        string insertion = close + separator + open;
        Document.Insert(at, insertion);
        Select(at + insertion.Length, 0);
        TextArea.Caret.BringCaretToView();
    }

    internal bool ContinueList()
    {
        if (IsReadOnly || SelectionLength != 0) return false;
        var line = Document.GetLineByOffset(CaretOffset);
        string value = Document.GetText(line);
        var match = MarkdownEditorCore.Prefix.Match(value);
        if (!match.Success || match.Groups["marker"].Value[0] == '#' || CaretOffset < line.Offset + match.Length || !CanFormat(line)) return false;
        if (value.AsSpan(match.Length).Trim().IsEmpty)
        {
            if (match.Groups["indent"].Length > 0 && CurrentBlock.Kind is BlockKind.Task or BlockKind.List)
            {
                IndentList(true);
                return true;
            }
            Document.Remove(line.Offset, line.Length);
            CaretOffset = line.Offset;
            return true;
        }
        string prefix = MarkdownEditorCore.NextListPrefix(match);
        var insertion = TextUtilities.GetNewLineFromDocument(Document, line.LineNumber) + prefix;
        using (Document.RunUpdate())
        {
            SplitFormatted(CaretOffset, insertion);
            if (int.TryParse(match.Groups["number"].Value, out int number))
            {
                string indent = match.Groups["indent"].Value;
                var following = Document.GetLineByOffset(CaretOffset).NextLine;
                for (; following != null; following = following.NextLine)
                {
                    var item = MarkdownEditorCore.Prefix.Match(Document.GetText(following));
                    if (!item.Success) break;
                    if (item.Groups["indent"].Length > indent.Length) continue;
                    if (item.Groups["indent"].Value != indent || item.Groups["marker"].Value[^1] != match.Groups["marker"].Value[^1] ||
                        !int.TryParse(item.Groups["number"].Value, out int current) || current != ++number) break;
                    Document.Replace(following.Offset + indent.Length, item.Groups["number"].Length, (number + 1).ToString());
                }
            }
        }
        return true;
    }


    internal bool ClearBlockPrefix(int? position = null)
    {
        if (SelectionLength != 0) return false;
        var block = CurrentBlock;
        if (block.Kind is not (BlockKind.Heading or BlockKind.List or BlockKind.Task or BlockKind.Quote)) return false;
        var line = Document.GetLineByNumber(block.First);
        var prefix = MarkdownEditorCore.Prefix.Match(Document.GetText(line));
        if (!prefix.Success || (position ?? CaretOffset) != block.Start + prefix.Length) return false;
        if (block.Kind is BlockKind.List or BlockKind.Task && block.Level > 0) IndentList(true);
        else Document.Remove(block.Start, prefix.Length);
        return true;
    }

    internal void SetBlockPrefix(string prefix, int first, int last, bool toggle)
    {
        var lines = Enumerable.Range(first, last - first + 1).Select(Document.GetLineByNumber).ToArray();
        if (!lines.All(CanFormat)) return;
        var original = lines.Select(line => MarkdownEditorCore.Prefix.Match(Document.GetText(line))).ToArray();
        bool ordered = prefix == "1. ";
        bool task = prefix == "- [ ] ";
        bool list = ordered || task || prefix == "- ";
        bool clear = toggle && original.All(m => prefix switch
        {
            "1. " => m.Groups["number"].Success,
            "- [ ] " => m.Groups["task"].Success,
            "- " => m.Groups["marker"].Value is "-" or "+" or "*" && !m.Groups["task"].Success,
            _ => m.Value.TrimStart() == prefix
        });
        int begin = SelectionStart, end = begin + SelectionLength;
        bool backward = CaretOffset == begin;
        using (Document.RunUpdate())
        {
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                var old = original[i];
                string next = clear ? "" : ordered ? (i + 1) + ". " :
                    task && old.Groups["task"].Success ? "- " + old.Groups["task"].Value + " " : prefix;
                if (list && !clear) next = old.Groups["indent"].Value + next;
                if (old.Value == next) continue;
                int Map(int offset) => offset < line.Offset ? offset :
                    Math.Max(line.Offset + next.Length, offset + next.Length - old.Length);
                begin = Map(begin);
                end = Map(end);
                Document.Replace(line.Offset, old.Length, next);
            }
        }
        if (backward) SelectRange(end, begin);
        else SelectRange(begin, end);
        TextArea.Caret.BringCaretToView();
    }

    internal void ToggleTask()
    {
        var doc = Document;
        int first = doc.GetLineByOffset(SelectionStart).LineNumber;
        int last = doc.GetLineByOffset(SelectionStart + Math.Max(0, SelectionLength - 1)).LineNumber;
        var tasks = Enumerable.Range(first, last - first + 1).Select(doc.GetLineByNumber).Where(CanFormat)
            .Select(l => (Line: l, Mark: MarkdownEditorCore.Prefix.Match(doc.GetText(l)).Groups["task"]))
            .Where(t => t.Mark.Success).ToArray();
        if (tasks.Length == 0) return;
        string value = tasks.All(t => t.Mark.Value[1] != ' ') ? " " : "x";
        using (doc.RunUpdate())
            foreach (var task in tasks) doc.Replace(task.Line.Offset + task.Mark.Index + 1, 1, value);
    }
}
