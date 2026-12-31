using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ICSharpCode.AvalonEdit.Document;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace HanLin.ToDo;

internal sealed record NoteLink(string Prefix, string Suffix)
{
    // Earlier editors could split a file name into adjacent links, or insert
    // a line break just inside the closing bracket. Preserve the number of rows
    // (and therefore block IDs) and the exact target spelling on recovery.
    internal static string RepairFileLinks(string source)
    {
        if (!source.Contains(")[") && !source.Contains("\n](")) return source;
        var document = new TextDocument(source);
        var links = new NoteMarkup(document).Links;
        StringBuilder? repaired = null;
        for (int i = links.Count - 1; i >= 0; i--)
        {
            var last = links[i];
            if (last.IsImage || last.Reference != null || NoteMarkdown.LocalPath(last.Url) is not { } path) continue;
            int first = i;
            var syntax = From(last, document);
            while (first > 0 && links[first - 1] is { Reference: null, IsImage: false } previous &&
                   previous.Span.End + 1 == links[first].Span.Start && previous.Url == last.Url &&
                   From(previous, document) == syntax)
                first--;

            var breakLine = last.LastChild is LineBreakInline lineBreak
                ? document.GetLineByOffset(lineBreak.Span.Start) : null;
            bool trailingBreak = breakLine?.NextLine is { Length: > 0 } next &&
                next.Offset < last.Span.End && source[next.Offset] == ']';
            if (first == i && !trailingBreak) continue;
            string label = string.Concat(links.GetRange(first, i - first + 1).Select(Label));
            if (trailingBreak) label = label.TrimEnd();
            // Distinct aliases pointing at the same file can legitimately be adjacent.
            if (first < i && label != Path.GetFileName(Path.TrimEndingDirectorySeparator(path)))
            {
                if (!trailingBreak)
                {
                    i = first;
                    continue;
                }
                first = i;
            }
            int start = links[first].Span.Start;
            var replacement = new StringBuilder(syntax.Prefix);
            for (int n = first; n <= i; n++)
            {
                int from = links[n].FirstChild!.Span.Start;
                int to = links[n].LastChild!.Span.End + 1;
                if (n == i && trailingBreak) to = breakLine!.EndOffset;
                replacement.Append(source, from, to - from);
            }
            replacement.Append(syntax.Suffix);
            if (trailingBreak) replacement.Append(source, breakLine!.EndOffset, breakLine.DelimiterLength);
            repaired ??= new StringBuilder(source);
            repaired.Remove(start, last.Span.End + 1 - start).Insert(start, replacement.ToString());
            i = first;
        }
        return repaired?.ToString() ?? source;
    }

    internal static bool TryAddress(string address, string selected, out (string Label, string Url, string Source) link)
    {
        link = default;
        if (address.AsSpan().ContainsAny('\r', '\n', '\0')) return false;
        string label = selected.Trim();
        if (label.AsSpan().ContainsAny('\r', '\n', '\uE000')) return false;
        var target = address.Trim().Trim('"');
        if (NoteMarkdown.LocalPath(target) is { } path && path.IndexOfAny(['<', '>', '"', '|']) < 0)
        {
            var file = FilePart(path);
            if (label.Length > 0) file = file with { Text = label };
            link = (file.Text, path, FileMarkdown(file));
            return true;
        }
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0) return false;
        if (label.Length == 0) label = target;
        var url = uri.AbsoluteUri.Replace("|", "%7C");
        link = (label, url, $"[{Escape(label)}](<{url}>)");
        return true;
    }

    internal static TextNotePart FilePart(string path)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return new TextNotePart(name.Length > 0 ? name : path, path);
    }

    internal static string FileMarkdown(TextNotePart part) =>
        $"[{Escape(part.Text)}](<{part.Path!.Replace("%", "%25").Replace('\\', '/')}>)";

    internal static NoteLink From(LinkInline link, TextDocument document)
    {
        int start = link.FirstChild?.Span.Start ?? link.Span.Start + 2;
        int end = link.LastChild?.Span.End + 1 ?? start;
        if (link.LastChild is LineBreakInline && document.GetLineByOffset(link.LastChild.Span.Start).NextLine is { } next)
            end = next.Offset;
        string prefix = document.GetText(link.Span.Start, start - link.Span.Start);
        string suffix = document.GetText(end, link.Span.End + 1 - end);
        // A shortcut or collapsed reference uses the old label as its lookup key.
        if (link.Reference != null && suffix is ("]" or "][]"))
            suffix = "][" + document.GetText(start, end - start) + "]";
        return new NoteLink(prefix, suffix);
    }

    internal static string Label(LinkInline link) => string.Concat(link.Descendants().Select(item => item switch
    {
        LiteralInline literal => literal.Content.ToString(),
        CodeInline code => code.Content,
        HtmlEntityInline entity => entity.Transcoded.ToString(),
        LineBreakInline => " ",
        HtmlInline html => html.Tag,
        _ => ""
    }));

    internal static string Escape(string text) =>
        Regex.Replace(text, @"[\\\[\]|*_`~<^]|[+=](?=[+=])|&(?=#?\w+;)", @"\$&");
}
