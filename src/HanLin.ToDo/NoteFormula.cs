using System;
using System.Collections.Generic;
using System.Linq;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace HanLin.ToDo;

// Offsets are always UTF-16 source positions. The original delimiters, spaces
// and newlines survive preview, clipboard, table serialization and undo.
internal sealed record NoteFormula(int Start, string Raw, string Open, string Close)
{
    internal const char Placeholder = '\uF8FE';
    internal int End => Start + Raw.Length;
    internal bool Display => Open is "$$" or @"\[";
    internal string Body => Raw[Open.Length..^Close.Length].Trim();
    internal bool Multiline => Raw.AsSpan().ContainsAny('\r', '\n');

    private static readonly System.Buffers.SearchValues<char> Context =
        System.Buffers.SearchValues.Create("`[<~\t");
    internal static bool NeedsContext(string text) =>
        (text.Contains('$') || text.Contains(@"\(") || text.Contains(@"\[")) &&
        (text.AsSpan().ContainsAny(Context) || text.Contains("    ", StringComparison.Ordinal));

    internal static string Protect(string source, MarkdownDocument? parsed, List<NoteFormula> formulas)
    {
        if (!source.Contains('$') && !source.Contains(@"\(") && !source.Contains(@"\[")) return source;
        var excluded = parsed?.Descendants().Where(n => n is CodeInline or CodeBlock or LinkInline or
            AutolinkInline or HtmlInline or HtmlBlock or LinkReferenceDefinition)
            .Select(n => n.Span).OrderBy(s => s.Start).ToArray() ?? [];
        int next = 0, first = -1;
        bool onOwnLine = false, multiline = false;
        bool StartsLine(int at)
        {
            for (int j = at - 1; j >= 0 && source[j] is not ('\r' or '\n'); j--)
                if (source[j] is not (' ' or '\t')) return false;
            return true;
        }
        string open = "", close = "";
        char[]? masked = null;
        for (int i = 0; i < source.Length; i++)
        {
            while (next < excluded.Length && excluded[next].End < i) next++;
            if (next < excluded.Length && excluded[next].Start <= i)
            {
                // Indented TeX inside a display equation is often misread as
                // CommonMark code. An opening delimiter inside code stays literal.
                if (first < 0 || open is not ("$$" or @"\[") || excluded[next].Start < source.Length &&
                    source[excluded[next].Start] is '`' or '~')
                {
                    first = -1;
                    i = excluded[next].End;
                    continue;
                }
            }
            char ch = source[i];
            if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < source.Length && source[i + 1] == '\n') i++;
                if (first >= 0)
                {
                    int j = i + 1;
                    while (j < source.Length && source[j] is ' ' or '\t') j++;
                    // Only a display delimiter on its own line may cross rows.
                    // A blank paragraph, pipe table or fence ends unfinished math.
                    if (!onOwnLine || open is "$" or @"\(" || j >= source.Length ||
                        source[j] is '\r' or '\n' or '|' || source.AsSpan(j).StartsWith("```") ||
                        source.AsSpan(j).StartsWith("~~~")) first = -1;
                    else multiline = true;
                }
                continue;
            }
            if (ch == '\uE000')
            {
                first = -1;
                continue;
            }
            if (ch is not ('$' or '\\')) continue;
            char following = i + 1 < source.Length ? source[i + 1] : '\0';
            if (first >= 0 && source.AsSpan(i).StartsWith(close, StringComparison.Ordinal))
            {
                bool single = close == "$";
                if (!single && multiline && !StartsLine(i)) continue;
                if (single && (char.IsWhiteSpace(source[i - 1]) ||
                    char.IsDigit(following) && char.IsDigit(source[first + 1])))
                {
                    first = -1;
                }
                else
                {
                    int end = i + close.Length;
                    if (!source.AsSpan(first + open.Length, i - first - open.Length).Trim().IsEmpty)
                    {
                        var item = new NoteFormula(first, source[first..end], open, close);
                        formulas.Add(item);
                        // Hide TeX operators from Markdig without changing offsets,
                        // table boundaries or the number of source lines.
                        masked ??= source.ToCharArray();
                        for (int j = first; j < end; j++)
                            if (masked[j] is not ('\r' or '\n')) masked[j] = Placeholder;
                    }
                    i = end - 1;
                    first = -1;
                    continue;
                }
            }
            if (ch == '\\')
            {
                if (first < 0 && following is '(' or '[')
                {
                    first = i;
                    onOwnLine = StartsLine(i);
                    multiline = false;
                    (open, close) = following == '(' ? (@"\(", @"\)") : (@"\[", @"\]");
                }
                if (following is not ('\n' or '\r')) i++;
                continue;
            }
            if (first >= 0) continue;
            if (following == '$')
            {
                onOwnLine = StartsLine(i);
                multiline = false;
                first = i++;
                open = close = "$$";
            }
            else if (!char.IsWhiteSpace(following))
            {
                first = i;
                multiline = onOwnLine = false;
                open = close = "$";
            }
        }
        return masked == null ? source : new string(masked);
    }
}
