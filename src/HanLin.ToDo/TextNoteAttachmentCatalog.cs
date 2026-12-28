using System;
using System.Collections.Generic;

namespace HanLin.ToDo;

/// <summary>Owns the transient token mapping used while a text note is edited.</summary>
internal sealed class TextNoteAttachmentCatalog
{
    internal static readonly System.Text.RegularExpressions.Regex Token = new(@"\uE000[0-9a-f]{32}\uE001");
    private readonly Dictionary<string, TextNotePart> items = new(StringComparer.Ordinal);

    public string Add(TextNotePart part)
    {
        string token;
        do token = $"\uE000{Guid.NewGuid():N}\uE001";
        while (items.ContainsKey(token));
        items.Add(token, part);
        return token;
    }

    public bool TryGet(string token, out TextNotePart part) => items.TryGetValue(token, out part!);
}
