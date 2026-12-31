using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HanLin.ToDo;

internal sealed record TextNoteInfo(string Title, DateOnly Date, string? Archive);

internal sealed record TextNoteState
{
    public const string DefaultTitle = "文本便签";

    public string Title { get; init; } = DefaultTitle;
    public DateOnly? Date { get; init; }
    public string? Archive { get; init; }
    public byte[]? Rtf { get; init; }
    public TextNotePart[][]? Content { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BlockKey[]? BlockKeys { get; init; }
    public int? Left { get; init; }
    public int? Top { get; init; }
    public int Width { get; init; } = 284;
    public int Height { get; init; } = 236;
    public NotePixels? Pixels { get; init; }
    public int? Scale { get; init; }
    public bool Pinned { get; init; } = true;
    public bool Locked { get; init; }
    public bool Visible { get; init; } = true;

    public static string NormalizeTitle(string? title)
    {
        string cleaned = title?.Replace('\r', ' ').Replace('\n', ' ').Trim() ?? "";
        return cleaned.Length == 0 ? DefaultTitle : cleaned;
    }
}

internal sealed record TextNotePart(string Text = "", string? Path = null, byte[]? Image = null,
    bool Bold = false, bool Italic = false, bool Underline = false, bool LineBreak = false);

internal sealed class TextNoteStore(string directory)
{
    private string FilePath(Guid id) => Path.Combine(directory, id.ToString("N") + ".json");
    private string OrderPath => Path.Combine(directory, "order.json");

    public IEnumerable<Guid> List(out Exception? orderError)
    {
        orderError = null;
        Guid[] available;
        try
        {
            available = new DirectoryInfo(directory).GetFiles("*.json")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.Name, StringComparer.Ordinal)
                .Select(file => Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out Guid id)
                    ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        if (available.Length == 0)
            return available;

        try
        {
            var order = JsonSerializer.Deserialize<Guid[]>(File.ReadAllText(OrderPath))
                ?? throw new JsonException("便签排序文件缺少内容。");
            // Unlisted files join the front, including notes recovered after an incomplete save.
            return available.Except(order).Concat(order.Intersect(available)).ToArray();
        }
        catch (FileNotFoundException)
        {
            return available;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            orderError = ex;
            return available;
        }
    }

    public void SaveOrder(IReadOnlyList<Guid> order) =>
        AtomicFile.Write(OrderPath, JsonSerializer.Serialize(order));

    public TextNoteState Read(Guid id)
    {
        using var input = File.OpenRead(FilePath(id));
        // Older files may have been saved with a UTF-16/32 BOM. Normal saves are UTF-8.
        int first = input.ReadByte();
        input.Position = 0;
        TextNoteState? note;
        if (first is 0xFF or 0xFE or 0)
        {
            using var reader = new StreamReader(input);
            note = JsonSerializer.Deserialize<TextNoteState>(reader.ReadToEnd());
        }
        else note = JsonSerializer.Deserialize<TextNoteState>(input);
        if (note == null) throw new JsonException("便签文件缺少内容。");
        if (note.Content?.Any(row => row is null || row.Any(part => part?.Text is null)) == true)
            throw new JsonException("便签正文结构无效。");
        return note with
        {
            Title = TextNoteState.NormalizeTitle(note.Title),
            Date = note.Date ?? DateOnly.FromDateTime(File.GetLastWriteTime(FilePath(id))),
            Archive = string.IsNullOrWhiteSpace(note.Archive) ? null : note.Archive.Trim()
        };
    }

    public void Save(Guid id, TextNoteState note)
    {
        Directory.CreateDirectory(directory);
        AtomicFile.WriteJson(FilePath(id), note);
    }

    public bool Recycle(Guid id) => RecycleBin.Delete(FilePath(id));
}
