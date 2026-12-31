using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HanLin.ToDo;

internal static class TextNoteContentCodec
{
    public static string Load(IEnumerable<IEnumerable<TextNotePart>> content, Func<TextNotePart, string> attach)
    {
        var source = new StringBuilder();
        foreach (var line in content)
        {
            foreach (var part in line)
            {
                if (part.Image != null || part.Path != null) source.Append(attach(part));
                else if (part.LineBreak) source.Append('\n');
                else if (part.Text.Length != 0)
                {
                    string marker = (part.Bold ? "**" : "") + (part.Italic ? "*" : "");
                    if (part.Underline) source.Append("<u>");
                    source.Append(marker).Append(part.Text).Append(marker);
                    if (part.Underline) source.Append("</u>");
                }
            }
            source.Append('\n');
        }
        if (source.Length > 0) source.Length--;
        return NoteLink.RepairFileLinks(source.ToString());
    }

    public static TextNotePart[][] Capture(string text, TextNoteAttachmentCatalog attachments) =>
        text.ReplaceLineEndings("\n").Split('\n').Select(line => CaptureLine(line, attachments)).ToArray();

    public static string ToMarkdown(string text, TextNoteAttachmentCatalog attachments, bool filePaths = false) => TextNoteAttachmentCatalog.Token.Replace(text, match =>
    {
        if (!attachments.TryGet(match.Value, out var part)) return match.Value;
        if (part.Path != null) return filePaths ? part.Path : NoteLink.FileMarkdown(part);
        var type = System.IO.Path.GetExtension(part.Text).TrimStart('.').ToLowerInvariant();
        if (type == "jpg") type = "jpeg";
        return $"![{NoteLink.Escape(part.Text)}](data:image/{type};base64,{Convert.ToBase64String(part.Image!)})";
    });

    private static TextNotePart[] CaptureLine(string line, TextNoteAttachmentCatalog attachments)
    {
        if (line.Length == 0) return [];
        if (!line.Contains('\uE000')) return [new TextNotePart(line)];

        var parts = new List<TextNotePart>();
        int start = 0;
        foreach (Match match in TextNoteAttachmentCatalog.Token.Matches(line))
        {
            if (!attachments.TryGet(match.Value, out var attachment)) continue;
            if (match.Index > start) parts.Add(new TextNotePart(line[start..match.Index]));
            parts.Add(attachment);
            start = match.Index + match.Length;
        }
        if (start < line.Length) parts.Add(new TextNotePart(line[start..]));
        return parts.ToArray();
    }
}
