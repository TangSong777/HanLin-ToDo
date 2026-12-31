using System;
using System.Collections.Generic;
using ICSharpCode.AvalonEdit.Document;

namespace HanLin.ToDo;

// Toggle the weight of the selected text, not the delimiters at its edges.
// All positions refer to the original document until the single undo group.
internal static class NoteBold
{
    [Flags]
    private enum Part : byte { Plain = 0, Bold = 1, Delimiter = 2, Hidden = 4, Selected = 8 }

    internal static (int Start, int End)? Toggle(TextDocument doc, NoteMarkup markup,
        int start, int end, Func<DocumentLine, bool> canFormat)
    {
        // Include the full runs at both ends so that splitting and joining
        // work even when the selection starts or ends inside a hidden marker.
        int left = start, right = end;
        var spans = new List<(int Start, int End)>();
        foreach (var span in markup.Strong)
        {
            if (span.Start > right) break;
            if (span.End < left) continue;
            if (markup.Tables.Count > 0 && markup.Tables.ContainsKey(doc.GetLineByOffset(span.Start).LineNumber)) continue;
            left = Math.Min(left, span.Start);
            right = Math.Max(right, span.End);
            spans.Add(span);
        }
        var source = doc.GetText(left, right - left);
        var parts = new Part[source.Length];
        foreach (var span in spans)
        {
            int a = span.Start - left, b = span.End - left;
            for (int i = a; i < b; i++) parts[i] |= Part.Bold;
            parts[a] |= Part.Delimiter;
            parts[a + 1] |= Part.Delimiter;
            parts[b - 2] |= Part.Delimiter;
            parts[b - 1] |= Part.Delimiter;
        }

        // Make one decision across all rows. Hidden syntax and spaces don't
        // vote, and block prefixes and hard line breaks never acquire weight.
        bool any = false, remove = true;
        for (var line = doc.GetLineByOffset(left); line != null && line.Offset < right; line = line.NextLine)
        {
            int row = line.Offset - left, limit = line.EndOffset - left;
            for (int i = Math.Max(0, limit); i < limit + line.DelimiterLength && i < parts.Length; i++)
                parts[i] = Part.Plain;
            if (!canFormat(line) || markup.Tables.ContainsKey(line.LineNumber) || markup.IsCodeLine(line.LineNumber)) continue;
            int prefix = MarkdownEditorCore.Prefix.Match(doc.GetText(line)).Length;
            for (int i = Math.Max(0, row); i < row + prefix && i < parts.Length; i++) parts[i] &= ~Part.Bold;
            int a = Math.Max(start - left, row + prefix), b = Math.Min(end - left, limit);
            if (a >= b) continue;
            void Hide(int from, int to)
            {
                for (int i = Math.Max(a, from - left); i < Math.Min(b, to - left); i++)
                    parts[i] |= Part.Hidden;
            }
            foreach (var mark in markup.ForLine(line))
                if (mark.Style == "marker") Hide(mark.Start, mark.End);
            if (markup.MathByLine.TryGetValue(line.LineNumber, out var formulas))
                foreach (var formula in formulas) Hide(formula.Start, formula.End);
            bool content = false;
            for (int i = a; i < b; i++)
            {
                if ((parts[i] & Part.Hidden) != 0 || char.IsWhiteSpace(source[i])) continue;
                content = true;
                if ((parts[i] & Part.Bold) == 0) remove = false;
            }
            if (!content) continue;
            any = true;
            for (int i = a; i < b; i++) parts[i] |= Part.Selected;
        }
        if (!any) return null;

        // Keep other inline syntax, code, link targets and escaped stars
        // byte-for-byte. Only parsed strong delimiters can be removed.
        for (int i = 0; i < parts.Length; i++)
        {
            if ((parts[i] & Part.Selected) == 0) continue;
            if (remove) parts[i] &= ~Part.Bold;
            else parts[i] |= Part.Bold;
        }
        // CommonMark cannot open or close emphasis against whitespace.
        Trim(0, 1);
        Trim(parts.Length - 1, -1);
        void Trim(int at, int step)
        {
            bool inside = false;
            for (int i = at; i >= 0 && i < parts.Length; i += step)
            {
                if ((parts[i] & Part.Delimiter) != 0) continue;
                if (!inside && char.IsWhiteSpace(source[i])) parts[i] &= ~Part.Bold;
                inside = (parts[i] & Part.Bold) != 0;
            }
        }

        // Emit edits for delimiter boundaries only. Leave untouched text,
        // line identities and attachment anchors in place.
        var edits = new List<(int Offset, int Length, string Marker)>();
        int first = -1, last = -1, delta = 0, boundary = 0;
        bool bold = false;
        for (int i = 0; i <= parts.Length; i++)
        {
            var part = i == parts.Length ? Part.Plain : parts[i];
            if ((part & Part.Delimiter) != 0) continue;
            bool next = (part & Part.Bold) != 0;
            string marker = next == bold ? "" : "**";
            int length = i - boundary;
            if (!source.AsSpan(boundary, length).SequenceEqual(marker))
            {
                edits.Add((left + boundary, length, marker));
                delta += marker.Length - length;
            }
            if ((part & Part.Selected) != 0)
            {
                if (first < 0) first = left + i + delta;
                last = left + i + delta + 1;
            }
            bold = next;
            boundary = i + 1;
        }
        if (first < 0) return null;
        using (doc.RunUpdate())
            for (int i = edits.Count - 1; i >= 0; i--)
            {
                var edit = edits[i];
                doc.Replace(edit.Offset, edit.Length, edit.Marker);
            }
        return (first, last);
    }
}
