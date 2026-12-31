using System;
using System.Buffers;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using ICSharpCode.AvalonEdit.Document;
using Markdig;
using Markdig.Parsers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Markdig.Extensions.Tables;

namespace HanLin.ToDo;

internal sealed class NoteMarkup
{
    private static readonly MarkdownPipeline Pipeline = CreatePipeline();
    private static readonly SearchValues<char> Syntax = SearchValues.Create("#*_-+`~=^<>[]|\t$\\");
    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder().UsePreciseSourceLocation().UseEmphasisExtras().UsePipeTables();
        builder.BlockParsers.Replace<HeadingBlockParser>(new NoteHeadingParser());
        builder.BlockParsers.Replace<ParagraphBlockParser>(new NoteParagraphParser());
        return builder.Build();
    }

    // Markdig accepts a run of hashes alone as an empty heading. Keep it editable
    // as paragraph text until the same space required by the editor commands.
    private sealed class NoteHeadingParser : HeadingBlockParser
    {
        public override BlockState TryOpen(BlockProcessor processor) =>
            MarkdownEditorCore.Prefix.IsMatch(processor.Line.AsSpan())
                ? base.TryOpen(processor)
                : BlockState.None;
    }

    // A plain paragraph typed immediately after a pipe table belongs to the next block.
    // Let Markdig parse both blocks at their original source offsets.
    private sealed class NoteParagraphParser : ParagraphBlockParser
    {
        // Long runs of independent paragraphs otherwise become one enormous
        // inline token stream. Split at a block boundary, preserving multiline
        // links, code spans, emphasis, setext headings and table lookahead.
        private static bool Independent(ReadOnlySpan<char> row)
        {
            if (row.ContainsAny(Continuation) || row.EndsWith("  ")) return false;
            int pairs = 0;
            for (int i = 0; i < row.Length; i++)
            {
                if (row[i] != '*') continue;
                if (i + 1 == row.Length || row[++i] != '*') return false;
                pairs++;
            }
            return pairs % 2 == 0;
        }

        private static readonly SearchValues<char> Continuation = SearchValues.Create("|`[]<~^+=_\\");
        public override BlockState TryContinue(BlockProcessor processor, Block block)
        {
            if (block is ParagraphBlock paragraph && paragraph.Lines.Count >= 2 &&
                !processor.Line.AsSpan().Contains('|'))
            {
                // A pasted table may follow prose in the same Markdown paragraph.
                // Only scan the preceding run of pipe rows when that run ends.
                var lines = paragraph.Lines.Lines;
                for (int i = paragraph.Lines.Count - 1; i > 0; i--)
                {
                    var row = lines[i].Slice.AsSpan();
                    if (!row.Contains('|')) break;
                    if (row.Contains('-') && !row.ContainsAnyExcept("|-: \t") &&
                        lines[i - 1].Slice.AsSpan().Contains('|'))
                    {
                        processor.Close(block);
                        return BlockState.None;
                    }
                }
            }
            if (block is ParagraphBlock { Parent: MarkdownDocument } prose && prose.Lines.Count == 24 &&
                !processor.IsBlankLine && !processor.IsCodeIndent &&
                !processor.Line.AsSpan().TrimStart().StartsWith("=") &&
                !processor.Line.AsSpan().TrimStart().StartsWith("-"))
            {
                // Only inspect a bounded chunk. Keep ambiguous paragraphs in the
                // normal CommonMark parser, including lines with an open marker.
                for (int i = 0; i < prose.Lines.Count; i++)
                    if (!Independent(prose.Lines.Lines[i].Slice.AsSpan()))
                        return base.TryContinue(processor, block);
                processor.Close(block);
                return BlockState.None;
            }
            return base.TryContinue(processor, block);
        }
    }

    internal sealed record Mark(int Start, int End, string Style, string? Symbol = null, LinkInline? Link = null);
    private readonly Dictionary<int, List<Mark>> marks = new();
    private readonly List<(int Start, int TextStart, int TextEnd, int End)> wrappers = [];
    internal IEnumerable<(int Start, int TextStart, int TextEnd, int End)> Formatting => wrappers;
    internal List<(int Start, int End)> Strong { get; } = [];
    private readonly HashSet<int> codeLines = [];
    internal sealed record Row(Table Table, TableRow? Data, int Columns);
    internal Dictionary<int, Row> Tables { get; } = new();

    internal Dictionary<int, int> Fences { get; } = new();
    internal List<LinkInline> Links { get; } = [];
    internal List<NoteTarget> References { get; } = [];
    internal List<NoteFormula> Formulas { get; } = [];
    internal Dictionary<int, List<NoteFormula>> MathByLine { get; } = new();
    internal Dictionary<int, int> MathBlocks { get; } = new();
    private bool hasReferenceLinks;
    internal Dictionary<int, int> Headings { get; } = new();
    internal bool IsPlainText { get; }

    internal NoteMarkup(TextDocument document)
    {
        var source = document.Text;
        // CommonMark can also start indented code with four spaces.
        IsPlainText = !source.AsSpan().ContainsAny(Syntax) && !source.Contains("    ", StringComparison.Ordinal);
        if (IsPlainText) return;
        // Only pay for a preliminary parse if code, a link or HTML could
        // contain TeX-like text. Normal prose with equations needs one pass.
        var protection = NoteFormula.NeedsContext(source) ? Markdown.Parse(source, Pipeline) : null;
        string syntax = NoteFormula.Protect(source, protection, Formulas);
        var markdown = protection != null && ReferenceEquals(syntax, source) ? protection : Markdown.Parse(syntax, Pipeline);
        foreach (var formula in Formulas)
        {
            var first = document.GetLineByOffset(formula.Start);
            var last = document.GetLineByOffset(formula.End - 1);
            if (!MathByLine.TryGetValue(first.LineNumber, out var list))
                MathByLine[first.LineNumber] = list = [];
            list.Add(formula);
            if (formula.Display && source.AsSpan(first.Offset, formula.Start - first.Offset).Trim().IsEmpty &&
                source.AsSpan(formula.End, last.EndOffset - formula.End).Trim().IsEmpty)
                MathBlocks[first.LineNumber] = last.LineNumber;
        }
        void Add(int start, int end, string style, string? symbol = null, LinkInline? link = null)
        {
            if (start < 0 || start >= end || end > document.TextLength) return;
            for (var line = document.GetLineByOffset(start); line != null && line.Offset < end; line = line.NextLine)
            {
                if (!marks.TryGetValue(line.LineNumber, out var items))
                    marks[line.LineNumber] = items = [];
                items.Add(new(Math.Max(start, line.Offset), Math.Min(end, line.EndOffset), style, symbol, link));
            }
        }
        foreach (var item in markdown.Descendants())
        {
            int start = item.Span.Start, end = item.Span.End + 1;
            if (start < 0 || end > document.TextLength || start >= end) continue;
            switch (item)
            {
                // Pipe-table cells can have a wider source span than their
                // trimmed literal. Restore original TeX before any cell reads or
                // serializes this node, including fallback and editable views.
                case LiteralInline literal when Formulas.Count > 0 && literal.Content.AsSpan().Contains(NoteFormula.Placeholder):
                    var content = literal.Content.AsSpan();
                    int literalIndex = syntax.AsSpan(start, end - start).IndexOf(content);
                    literal.Content = literalIndex >= 0
                        ? new Markdig.Helpers.StringSlice(source, start + literalIndex, start + literalIndex + content.Length - 1)
                        : new Markdig.Helpers.StringSlice(source[start..end].Trim());
                    break;
                case Table table:
                    if (!TextNoteAttachmentCatalog.Token.IsMatch(source.AsSpan(start, end - start)))
                    {
                        var rows = table.OfType<TableRow>().ToArray();
                        int firstLine = document.GetLineByOffset(start).LineNumber;
                        int last = document.GetLineByOffset(end - 1).LineNumber;
                        if (rows.Length == 0 || last - firstLine != rows.Length) break;
                        // A flush-left table directly after a list or quote can be parsed
                        // as its lazy continuation. Never replace a nested row's prefix.
                        if (table.Parent is not MarkdownDocument &&
                            (table.Parent is not (ListItemBlock or QuoteBlock) ||
                             !IsFlushLeftTable(document, firstLine, last)))
                            break;
                        int columns = rows.Max(row => row.Count);
                        Tables[firstLine + 1] = new Row(table, null, columns);
                        for (int index = 0; index < rows.Length; index++)
                        {
                            int number = firstLine + index + (index == 0 ? 0 : 1);
                            Tables[number] = new Row(table, rows[index], columns);
                        }
                    }
                    break;
                case HeadingBlock heading:
                    Headings[document.GetLineByOffset(start).LineNumber] = heading.Level;
                    Add(start, end, "h" + heading.Level);
                    if (heading.Inline?.FirstChild is { } first)
                        Add(start, first.Span.Start, "marker");
                    else if (source[start] == '#')
                        Add(start, end, "marker");
                    break;
                case EmphasisInline emphasis:
                    int count = emphasis.DelimiterCount;
                    if (count == 2 && emphasis.DelimiterChar is '*' or '_')
                        Strong.Add((start, end));
                    wrappers.Add((start, start + count, end - count, end));
                    Add(start, end, emphasis.DelimiterChar switch
                    {
                        '~' when count == 2 => "strike",
                        '~' => "sub",
                        '^' => "sup",
                        '=' => "highlight",
                        '+' => "underline",
                        _ => count == 2 ? "bold" : "italic"
                    });
                    Add(start, start + count, "marker");
                    Add(end - count, end, "marker");
                    break;
                case CodeInline code:
                    wrappers.Add((start, start + code.DelimiterCount, end - code.DelimiterCount, end));
                    Add(start, end, "code");
                    Add(start, start + code.DelimiterCount, "marker");
                    Add(end - code.DelimiterCount, end, "marker");
                    break;
                case CodeBlock:
                    var firstCodeLine = document.GetLineByOffset(start);
                    var lastCodeLine = document.GetLineByOffset(end - 1);
                    if (item is FencedCodeBlock { ClosingFencedCharCount: 0 } open)
                    {
                        // Markdig omits the final empty line of an unfinished top-level fence.
                        int lastNumber = open.Parent is MarkdownDocument ? document.LineCount :
                            Math.Min(document.LineCount, firstCodeLine.LineNumber + open.Lines.Count);
                        lastCodeLine = document.GetLineByNumber(lastNumber);
                        end = lastCodeLine.EndOffset;
                    }
                    for (int n = firstCodeLine.LineNumber; n <= lastCodeLine.LineNumber; n++)
                        codeLines.Add(n);
                    Add(start, end, "code");
                    if (item is FencedCodeBlock fenced)
                    {
                        var opening = document.GetLineByOffset(start);
                        Add(start, opening.EndOffset, "marker");
                        var closing = lastCodeLine;
                        Fences[opening.LineNumber] = closing.LineNumber;
                        if (fenced.ClosingFencedCharCount > 0 && closing != opening && document.GetText(closing).Trim().StartsWith(new string(fenced.FencedChar, 3)))
                            Add(closing.Offset, closing.EndOffset, "marker");
                    }
                    break;
                case LinkInline { IsImage: true } image when
                    document.GetLineByOffset(start) == document.GetLineByOffset(end - 1) &&
                    (NoteImage.IsData(image.Url) ||
                     NoteMarkdown.LocalPath(image.Url) is { } path && NoteImage.Supports(path)):
                    if (image.Reference != null) hasReferenceLinks = true;
                    Links.Add(image);
                    // Both ![](...) and ![label](...) occupy one visual column.
                    wrappers.Add((start, start + 2, image.LastChild?.Span.End + 1 ?? start + 2, end));
                    Add(start, end, "link", image.Url, image);
                    break;
                case LinkInline link when link.FirstChild != null && link.LastChild != null:
                    if (link.Reference != null) hasReferenceLinks = true;
                    if (!link.IsImage)
                    {
                        Links.Add(link);
                        if (NoteTarget.TryParse(link.Url, out var target)) References.Add(target);
                    }
                    wrappers.Add((start, link.FirstChild.Span.Start, link.LastChild.Span.End + 1, end));
                    Add(start, end, "link", link.Url, link);
                    foreach (var literal in link.Descendants<LiteralInline>())
                        if (literal.IsFirstCharacterEscaped && source[literal.Span.Start] == '\\')
                            Add(literal.Span.Start, literal.Span.Start + 1, "marker");
                    Add(start, link.FirstChild.Span.Start, "marker");
                    Add(link.LastChild.Span.End + 1, end, "marker");
                    break;
                case ListItemBlock list when list.Parent is ListBlock { IsOrdered: false }:
                    var line = document.GetLineByOffset(start);
                    var prefix = document.GetText(start, Math.Min(6, line.EndOffset - start));
                    if (prefix.Length == 6 && prefix[0] is '-' or '+' or '*' &&
                        (prefix[1..] == " [ ] " || prefix[1..].Equals(" [x] ", StringComparison.OrdinalIgnoreCase)))
                        Add(start, start + 5, "marker", prefix[3] == ' ' ? "☐" : "☑");
                    else if (prefix.Length > 0 && prefix[0] is '-' or '*' or '+')
                        Add(start, start + 1, "marker", "•");
                    break;
                case ThematicBreakBlock:
                    Add(start, end, "marker", "────────");
                    break;
                case QuoteBlock:
                    Add(start, end, "quote");
                    for (var row = document.GetLineByOffset(start); row != null && row.Offset < end; row = row.NextLine)
                        if (document.GetCharAt(row.Offset) == '>')
                            Add(row.Offset, row.Offset + 1, "marker", "▏");
                    break;
            }
        }
        foreach (Match match in Regex.Matches(syntax, "<u>[^\\r\\n]*?</u>", RegexOptions.IgnoreCase))
        {
            int end = match.Index + match.Length;
            if (codeLines.Contains(document.GetLineByOffset(match.Index).LineNumber) ||
                ForLine(document.GetLineByOffset(match.Index)).Any(m =>
                    m.Style == "code" && match.Index >= m.Start && match.Index < m.End)) continue;
            wrappers.Add((match.Index, match.Index + 3, end - 4, end));
            Add(match.Index, end, "underline");
            Add(match.Index, match.Index + 3, "marker");
            Add(end - 4, end, "marker");
        }
        wrappers.Sort((a, b) => a.Start.CompareTo(b.Start));
    }

    private static bool IsFlushLeftTable(TextDocument document, int first, int last)
    {
        for (int number = first; number <= last; number++)
        {
            var line = document.GetLineByNumber(number);
            if (line.Length == 0 || document.GetCharAt(line.Offset) != '|')
                return false;
        }
        return true;
    }

    internal bool IsCodeLine(int number) => codeLines.Contains(number);

    // Compare the parsed result on untouched rows. Inline link actions capture a
    // document version and checkboxes capture an offset, so refresh those bindings.
    internal bool SameFormatting(NoteMarkup previous, int line, int changed, int delta)
    {
        // Rebuild formula views if their positions or content changed. Their
        // edit actions refer to source ranges, not just the displayed text.
        if (MathByLine.ContainsKey(line) || previous.MathByLine.ContainsKey(line)) return false;
        int shift = line > changed ? delta : 0;
        // Outside the edited line a complete, unchanged table can keep its grids.
        // Reference-style links may depend on a definition elsewhere in the note.
        if (Tables.TryGetValue(line, out var row))
            return !Tables.ContainsKey(changed) && !previous.Tables.ContainsKey(changed) &&
                !hasReferenceLinks && !previous.hasReferenceLinks &&
                previous.Tables.TryGetValue(line, out var old) && old.Columns == row.Columns &&
                old.Table.Span.Start + shift == row.Table.Span.Start &&
                old.Table.Span.End + shift == row.Table.Span.End;
        if (previous.Tables.ContainsKey(line)) return false;
        var before = previous.marks.GetValueOrDefault(line);
        var after = marks.GetValueOrDefault(line);
        if (before == null || after == null) return before == after;
        if (before.Count != after.Count) return false;
        for (int i = 0; i < after.Count; i++)
        {
            var a = before[i];
            var b = after[i];
            if (a.Start + shift != b.Start || a.End + shift != b.End || a.Style != b.Style ||
                a.Symbol != b.Symbol || b.Link != null || (shift != 0 && b.Symbol is "☐" or "☑")) return false;
        }
        return true;
    }

    internal readonly record struct EditRange(int Start, int End, string Close = "", string Open = "",
        string CopyPrefix = "", string CopySuffix = "");

    internal EditRange CompleteSelection(TextDocument document, int start, int end)
    {
        // Expand innermost formatting first, including hidden delimiters at either edge.
        for (int i = wrappers.Count - 1; i >= 0; i--)
        {
            var span = wrappers[i];
            if (end <= span.Start || start >= span.End) continue;
            if (end <= span.TextStart && start < span.Start)
                end = span.Start;
            else if (start >= span.TextEnd && end > span.End)
                start = span.End;
            else if (start <= span.TextStart && end >= span.TextEnd)
            {
                start = Math.Min(start, span.Start);
                end = Math.Max(end, span.End);
            }
            else if (start >= span.Start && start < span.TextStart && end <= span.TextEnd)
                start = span.TextStart;
            else if (end > span.TextEnd && end <= span.End && start >= span.TextStart)
                end = span.TextEnd;
        }
        if (end <= start) return new EditRange(end, end);

        // If a selection crosses an inline boundary, keep its other half well formed.
        string close = "", open = "", copyPrefix = "", copySuffix = "";
        foreach (var span in wrappers)
        {
            if (span.Start >= end) break;
            if (span.End <= start) continue;
            bool leaves = start > span.TextStart && start < span.TextEnd && end >= span.End;
            bool enters = end > span.TextStart && end < span.TextEnd && start <= span.Start;
            if (!leaves && !enters) continue;
            string prefix = document.GetText(span.Start, span.TextStart - span.Start);
            string suffix = document.GetText(span.TextEnd, span.End - span.TextEnd);
            if (leaves)
            {
                close = suffix + close;
                copyPrefix += prefix;
            }
            else
            {
                open += prefix;
                copySuffix = suffix + copySuffix;
            }
        }
        return new EditRange(start, end, close, open, copyPrefix, copySuffix);
    }

    internal IEnumerable<Mark> ForLine(DocumentLine line) =>
        Tables.ContainsKey(line.LineNumber) ? [] : marks.GetValueOrDefault(line.LineNumber) ?? [];
}
