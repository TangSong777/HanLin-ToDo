using System;
using System.Collections.Generic;
using System.Linq;
using ICSharpCode.AvalonEdit.Document;
using Markdig.Extensions.Tables;

namespace HanLin.ToDo;

// The separator is a source line, but never a keyboard navigation target.
internal sealed class NoteTable(TextDocument document, NoteMarkup.Row data)
{
    internal int First => document.GetLineByOffset(data.Table.Span.Start).LineNumber;
    internal int Rows => data.Table.Count;
    internal int Columns => data.Columns;
    internal int LineAt(int row) => First + (row == 0 ? 0 : row + 1);
    internal int IndexOf(int line) => line == First ? 0 : line - First - 1;

    // Only the empty tail may be removed by dragging. Explicit menu deletes
    // remain available for populated rows and columns.
    internal int EmptyTail(bool rows)
    {
        int count = rows ? Rows : Columns;
        int keep = 1;
        for (int i = Rows - 1; i >= 0; i--)
        {
            var fields = Fields(document.GetLineByNumber(LineAt(i)), (TableRow)data.Table[i]);
            if (rows)
            {
                if (fields.Any(value => !string.IsNullOrWhiteSpace(value))) return Math.Min(Rows - 1, Rows - i - 1);
                continue;
            }
            keep = Math.Max(keep, fields.FindLastIndex(value => !string.IsNullOrWhiteSpace(value)) + 1);
            if (keep == count) return 0;
        }
        return count - keep;
    }

    // Empty and padded cells have no source span. Scan boundaries on their own
    // line, skipping pipes inside parsed content (e.g. code spans and escapes).
    private List<string> Fields(DocumentLine line, TableRow? row)
    {
        string text = document.GetText(line);
        var fields = new List<string>();
        int start = 0;
        int i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        if (i < text.Length && text[i] == '|') start = ++i;
        for (; i < text.Length; i++)
        {
            if (row != null && fields.Count < row.Count)
            {
                var span = row[fields.Count].Span;
                if (span.Length > 0 && span.Start == line.Offset + i && span.End < line.EndOffset)
                {
                    i = span.End - line.Offset;
                    continue;
                }
            }
            if (text[i] == '\\' && i + 1 < text.Length) { i++; continue; }
            if (text[i] != '|') continue;
            fields.Add(text[start..i]);
            start = i + 1;
        }
        if (!text.AsSpan(start).Trim().IsEmpty) fields.Add(text[start..]);
        while (fields.Count < Columns) fields.Add(" ");
        return fields;
    }

    private static string Join(List<string> fields) => "|" + string.Join('|', fields) + "|";

    internal string WithCell(DocumentLine line, int column, string value)
    {
        var fields = Fields(line, data.Data);
        fields[column] = " " + value + " ";
        return Join(fields);
    }

    internal void Paste(int row, int column, string[][] values)
    {
        int columns = Math.Max(Columns, column + values.Max(fields => fields.Length));
        int rows = Math.Max(Rows, row + values.Length);
        var lines = new List<string>();
        int first = First;
        for (int i = 0; i <= rows; i++)
        {
            int index = i > 0 ? i - 1 : 0;
            bool separator = i == 1;
            var fields = i <= Rows
                ? Fields(document.GetLineByNumber(first + i), separator ? null : (TableRow)data.Table[index])
                : new List<string>();
            while (fields.Count < columns) fields.Add(separator ? "---" : "   ");
            if (!separator && index >= row && index < row + values.Length)
            {
                var source = values[index - row];
                for (int c = 0; c < source.Length; c++)
                    fields[column + c] = " " + NoteLink.Escape(source[c]) + " ";
            }
            lines.Add(Join(fields));
        }
        int offset = document.GetLineByNumber(first).Offset;
        int end = document.GetLineByNumber(first + Rows).EndOffset;
        document.Replace(offset, end - offset, string.Join(TextUtilities.GetNewLineFromDocument(document, first), lines));
    }

    internal void ChangeRow(int index, bool insert, int count = 1)
    {
        var line = document.GetLineByNumber(LineAt(index - 1));
        if (index == 1) line = line.NextLine!; // header separator
        if (insert)
        {
            string newline = TextUtilities.GetNewLineFromDocument(document, line.LineNumber);
            var blank = newline + "|" + string.Concat(Enumerable.Repeat("   |", Columns));
            document.Insert(line.EndOffset, string.Concat(Enumerable.Repeat(blank, count)));
        }
        else
        {
            var last = document.GetLineByNumber(line.LineNumber + count);
            document.Remove(line.EndOffset, last.EndOffset - line.EndOffset);
        }
    }

    internal bool Move(int row, int column, int dy, int dx)
    {
        if (Math.Abs(dx) + Math.Abs(dy) != 1 || row < 0 || row >= Rows || column < 0 || column >= Columns ||
            row + dy < 0 || row + dy >= Rows || column + dx < 0 || column + dx >= Columns) return false;
        if (dy != 0)
        {
            var first = document.GetLineByNumber(LineAt(Math.Min(row, row + dy)));
            var last = document.GetLineByNumber(LineAt(Math.Max(row, row + dy)));
            string a = document.GetText(first), b = document.GetText(last);
            using (document.RunUpdate())
            {
                document.Replace(last.Offset, last.Length, a);
                document.Replace(first.Offset, first.Length, b);
            }
            return true;
        }
        // Alignment belongs to the column, so swap the separator cells too.
        RewriteColumns((fields, _) => (fields[column], fields[column + dx]) = (fields[column + dx], fields[column]));
        return true;
    }

    internal void Align(int column, string rule)
    {
        var separator = document.GetLineByNumber(First + 1);
        var fields = Fields(separator, null);
        fields[column] = " " + rule + " ";
        string updated = Join(fields);
        if (updated != document.GetText(separator)) document.Replace(separator, updated);
    }

    internal void ChangeColumn(int column, bool insert, int count = 1)
    {
        RewriteColumns((fields, separator) =>
        {
            if (insert) fields.InsertRange(column, Enumerable.Repeat(separator ? "---" : "   ", count));
            else fields.RemoveRange(column, count);
        });
    }

    private void RewriteColumns(Action<List<string>, bool> change)
    {
        var first = document.GetLineByNumber(First);
        var last = document.GetLineByNumber(First + Rows);
        var lines = new List<string>();
        for (var line = first; line != null && line.LineNumber <= last.LineNumber; line = line.NextLine)
        {
            bool separator = line.LineNumber == First + 1;
            var row = separator ? null : (TableRow)data.Table[IndexOf(line.LineNumber)];
            var fields = Fields(line, row);
            change(fields, separator);
            lines.Add(Join(fields));
        }
        document.Replace(first.Offset, last.EndOffset - first.Offset,
            string.Join(TextUtilities.GetNewLineFromDocument(document, First), lines));
    }
}
