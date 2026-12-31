using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace HanLin.ToDo;

internal static class NoteMarkdown
{
    internal static bool IsFilePath(string path) => path.Length > 0 && Path.IsPathFullyQualified(path)
        && !path.StartsWith(@"\\.\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal);

    internal static string? LocalPath(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        if (target.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
            target = uri.LocalPath;
        }
        else
        {
            if (target.Length >= 4 && target[0] == '/' && target[2] == ':')
                target = target[1..];
            if (!Path.IsPathFullyQualified(target)) return null;
            if (!target.Contains('\\')) target = Uri.UnescapeDataString(target);
        }
        target = target.Replace('/', '\\');
        return IsFilePath(target) ? target : null;
    }

    private static string Link(string label, string value)
    {
        var target = HtmlEntity.DeEntitize(value).Trim();
        if (LocalPath(target) is { } path && Uri.TryCreate(path, UriKind.Absolute, out var uri))
            return $"[{label}](<{uri.AbsoluteUri}>)";
        return $"[{label}]({target})";
    }

    public static string Paste(string text, string? html)
    {
        if (!string.IsNullOrEmpty(html))
        {
            const string start = "<!--StartFragment-->";
            int first = html.IndexOf(start, StringComparison.OrdinalIgnoreCase);
            int end = html.IndexOf("<!--EndFragment-->", StringComparison.OrdinalIgnoreCase);
            if (first >= 0 && end >= first + start.Length)
                html = html[(first + start.Length)..end];
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var root = doc.DocumentNode.SelectSingleNode("//body") ?? doc.DocumentNode;
            if (root.Descendants().Any(n => n.Name is "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
                or "strong" or "b" or "li" or "pre" or "blockquote" or "em" or "a" or "table" or "del" or "s" or "u"
                or "math" or "annotation" or "mark" or "sup" or "sub" or "code" || n.Attributes["data-content"] != null ||
                n.Name == "img" && NoteImage.IsData(n.Attributes["src"]?.Value)))
            {
                var converted = FromHtml(root, 0);
                if (!string.IsNullOrWhiteSpace(converted))
                    text = converted;
            }
        }

        // A single boxed expression copied as plain TeX has no Markdown
        // delimiters. Leave prose, examples, indented code and prices alone.
        if (text.StartsWith(@"\boxed", StringComparison.Ordinal) &&
            NoteTex.TryPrepare(text.TrimEnd(), out var tex) && tex.SingleBox)
        {
            var body = text.TrimEnd();
            text = body.AsSpan().ContainsAny('\r', '\n')
                ? "\\[\n" + body + "\n\\]" : @"\[" + body + @"\]";
        }

        // TeX and code are verbatim. Keep their internal alignment, whitespace
        // and escaped commands out of the prose cleanup pass.
        var mathLines = new HashSet<int>();
        if (text.Contains('$') || text.Contains(@"\(") || text.Contains(@"\["))
        {
            var raw = new ICSharpCode.AvalonEdit.Document.TextDocument(text);
            foreach (var formula in new NoteMarkup(raw).Formulas)
                for (var row = raw.GetLineByOffset(formula.Start); row != null && row.Offset < formula.End; row = row.NextLine)
                    mathLines.Add(row.LineNumber);
        }
        int lineNumber = 0;
        var result = new List<string>();
        string? fence = null;
        foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (mathLines.Contains(++lineNumber)) { result.Add(line); continue; }
            string left = line.TrimStart();
            if (fence != null)
            {
                result.Add(line);
                if (left.StartsWith(fence, StringComparison.Ordinal) && left.TrimEnd(fence[0], ' ').Length == 0)
                    fence = null;
                continue;
            }
            if (left.StartsWith("~~~") || left.StartsWith("```"))
                fence = new string(left[0], left.TakeWhile(ch => ch == left[0]).Count());
            if (left.Length == 0)
            {
                if (result.Count > 0 && result[^1] != "")
                    result.Add("");
                continue;
            }
            if (line.StartsWith("    ") || line.StartsWith('\t') || line.Contains('`') || fence != null)
            {
                result.Add(line);
                continue;
            }
            var clean = left.Replace('\u00a0', ' ').Replace("\u200b", "").Trim();
            if (clean.Contains("](") || clean.Contains("://"))
            {
                result.Add(line.TrimEnd());
                continue;
            }
            clean = Regex.Replace(clean, @"[ 　]{2,}", " ");
            clean = Regex.Replace(clean, @"(?<=[\u3400-\u9fff]) (?=[\u3400-\u9fff])", "");
            if (Regex.IsMatch(clean, @"^(?:[-+*>]|\d+[.)])\s"))
                clean = line[..(line.Length - left.Length)] + clean;
            if (line.EndsWith("  ", StringComparison.Ordinal))
                clean += "  ";
            result.Add(clean);
        }
        if (result.Count > 0 && result[^1] == "")
            result.RemoveAt(result.Count - 1);
        return NoteLink.RepairFileLinks(string.Join(Environment.NewLine, result));
    }

    private static string FromHtml(HtmlNode node, int depth)
    {
        if (depth > 80 || node.Name is "script" or "style" or "head" or "#comment")
            return "";
        if (node is HtmlTextNode text)
            return Regex.Replace(HtmlEntity.DeEntitize(text.Text), @"\s+", " ");
        if (node.Name == "img" && node.Attributes["src"] is { } src && NoteImage.IsData(src.Value))
        {
            string alt = HtmlEntity.DeEntitize(node.GetAttributeValue("alt", "")).ReplaceLineEndings(" ");
            return $"![{NoteLink.Escape(alt)}]({src.Value})";
        }
        string? type = node.Attributes["data-type"]?.Value;
        bool display = node.HasClass("katex-display") || type == "NodeMathBlock" ||
            (node.Name == "math" && node.Attributes["display"]?.Value == "block");
        if (display || type == "inline-math" || node.Name == "math" || node.HasClass("katex"))
        {
            var tex = node.Attributes["data-content"]?.Value ??
                node.Descendants("annotation").FirstOrDefault(a =>
                    a.Attributes["encoding"]?.Value.Equals("application/x-tex", StringComparison.OrdinalIgnoreCase) == true)?.InnerText;
            if (!string.IsNullOrWhiteSpace(tex))
            {
                var formula = HtmlEntity.DeEntitize(tex).Trim();
                return display ? "\n$$\n" + formula + "\n$$\n" : "$" + formula + "$";
            }
        }
        if (node.Name == "pre")
        {
            var code = HtmlEntity.DeEntitize(node.InnerText);
            string fence = code.Contains("```") ? "~~~" : "```";
            return $"\n{fence}\n{code.TrimEnd('\r','\n')}\n{fence}\n";
        }
        if (node.Name == "table")
        {
            var rows = node.SelectNodes("./thead/tr|./tbody/tr|./tr|./tfoot/tr");
            if (rows == null) return "";
            string Cell(HtmlNode cell)
            {
                var value = string.Concat(cell.ChildNodes.Select(child => FromHtml(child, depth + 1)));
                return value.Trim().ReplaceLineEndings("<br>").Replace("|", "\\|");
            }
            var values = rows.Select(row => row.ChildNodes.Where(cell => cell.Name is "td" or "th")
                .Select(Cell).ToArray()).Where(row => row.Length > 0).ToList();
            if (values.Count == 0) return "";
            int width = values.Max(row => row.Length);
            string Row(string[] cells) => "| " + string.Join(" | ",
                Enumerable.Range(0, width).Select(i => i < cells.Length ? cells[i] : "")) + " |";
            var lines = values.Select(Row).ToList();
            lines.Insert(1, Row(Enumerable.Repeat("---", width).ToArray()));
            return "\n\n" + string.Join("\n", lines) + "\n\n";
        }
        var inner = string.Concat(node.ChildNodes.Select(child => FromHtml(child, depth + 1)));
        var trimmed = inner.Trim();
        if (node.Name is "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
            return "\n" + new string('#', node.Name[1] - '0') + " " + trimmed + "\n";
        if (node.Name == "li")
        {
            var indent = new string(' ', 2 * node.Ancestors("li").Count());
            var marker = "- ";
            if (node.ParentNode.Name == "ol")
            {
                int start = node.ParentNode.GetAttributeValue("start", 1);
                marker = (start + node.ParentNode.ChildNodes.TakeWhile(n => n != node).Count(n => n.Name == "li")) + ". ";
            }
            return "\n" + indent + marker + trimmed + "\n";
        }
        return node.Name switch
        {
            "mark" => $"=={trimmed}==",
            "sup" => $"^{trimmed}^",
            "sub" => $"~{trimmed}~",
            "s" or "del" => $"~~{trimmed}~~",
            "u" => $"<u>{trimmed}</u>",
            "br" => "\n",
            "div" or "p" => inner + "\n",
            "b" or "strong" when trimmed.Length > 0 => $"**{trimmed}**",
            "i" or "em" when trimmed.Length > 0 => $"*{trimmed}*",
            "code" => $"`{inner}`",
            "blockquote" => "\n> " + trimmed.Replace("\n", "\n> ") + "\n",
            "a" when node.Attributes["href"] is { } href => Link(trimmed, href.Value),
            _ => inner
        };
    }
}
