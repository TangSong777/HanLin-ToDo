using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ICSharpCode.AvalonEdit.Document;

namespace HanLin.ToDo;

internal sealed record BlockKey(Guid Id, Guid[]? Aliases = null, bool Continuation = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal IEnumerable<Guid> Ids => (Aliases ?? []).Prepend(Id);
}

internal enum BlockKind { Paragraph, Heading, List, Task, Quote, Code, Formula, Table, Divider, Attachment }

internal sealed record NoteBlock(Guid Id, BlockKind Kind, int First, int Last, int Level, int Start, int End)
{
    internal int Length => End - Start;
}

internal sealed record BlockSnapshot(TextNotePart[][] Content, BlockKey[] Keys);

// The document owns block identities and the continuous WPF text buffer. Keep a key
// for each source row, including rows temporarily grouped into tables or fences.
internal sealed class BlockDocument
{
    private readonly TextDocument document;
    private readonly Func<NoteMarkup> parse;
    private BlockKey[] keys;
    private BlockKey[]? pending;
    internal object Revision { get; private set; } = new();
    private List<NoteBlock>? blocks;
    private int firstChanged;
    private int lastChanged;
    private bool atStart;
    private bool atEnd;
    private bool insertingBefore;
    private bool deletingWhole;
    internal IReadOnlyList<NoteBlock> Blocks => blocks ??= Build();
    internal BlockKey[] Keys => keys;

    internal BlockDocument(TextDocument document, Guid id, BlockKey[]? stored, Func<NoteMarkup> parse, TextNotePart[][] content)
    {
        this.document = document;
        this.parse = parse;
        var seen = new HashSet<Guid>();
        keys = new BlockKey[document.LineCount];
        for (int i = 0; i < keys.Length; i++)
        {
            if (stored?.Length == keys.Length && stored[i] is { } key && key.Id != Guid.Empty && seen.Add(key.Id))
            {
                keys[i] = i == 0 && key.Continuation ? key with { Continuation = false } : key;
                continue;
            }
            // Old notes can be referenced before their first save, even when closed.
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{id:N}/{i}")));
            var stable = new Guid(hash.AsSpan(0, 16));
            keys[i] = new BlockKey(seen.Add(stable) ? stable : Guid.NewGuid());
        }
        for (int i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            if (key.Aliases != null)
            {
                var aliases = key.Aliases.Where(alias => alias != Guid.Empty && seen.Add(alias)).ToArray();
                keys[i] = key with { Aliases = aliases.Length == 0 ? null : aliases };
            }
        }
        if (stored == null)
        {
            int index = 0;
            foreach (var row in content)
            {
                foreach (var part in row)
                    if (part.LineBreak && ++index < keys.Length)
                        keys[index] = keys[index] with { Continuation = true };
                index++;
            }
        }
        document.Changing += BeforeChange;
        document.Changed += AfterChange;
    }

    private void BeforeChange(object? sender, DocumentChangeEventArgs change)
    {
        if (!document.UndoStack.AcceptChanges) return;
        var first = document.GetLineByOffset(change.Offset);
        var last = document.GetLineByOffset(change.Offset + change.RemovalLength);
        firstChanged = first.LineNumber - 1;
        lastChanged = last.LineNumber - 1;
        atStart = first.Offset == change.Offset;
        atEnd = last.EndOffset == change.Offset + change.RemovalLength;
        deletingWhole = first != last && atStart && last.Offset == change.Offset + change.RemovalLength;
        insertingBefore = atStart && change.InsertionLength > 0 &&
            change.InsertedText.GetCharAt(change.InsertionLength - 1) is '\n' or '\r';
    }

    private void AfterChange(object? sender, DocumentChangeEventArgs change)
    {
        blocks = null;
        if (!document.UndoStack.AcceptChanges) return;
        var previous = Revision;
        Revision = new object();
        document.UndoStack.PushOptional(new RevisionChange(this, previous, Revision));
        var next = pending;
        pending = null;
        if (next?.Length != document.LineCount)
        {
            int removed = lastChanged - firstChanged;
            int added = document.LineCount - keys.Length + removed;
            if (removed == 0 && added == 0) return;
            if (added < 0)
            {
                // Splitting a CRLF pair in source mode can change the preceding line.
                firstChanged = Math.Max(0, firstChanged + added);
                lastChanged = firstChanged + keys.Length - document.LineCount;
                added = 0;
            }
            var changed = new BlockKey[added + 1];
            for (int i = 0; i < changed.Length; i++) changed[i] = new BlockKey(Guid.NewGuid());
            if (removed == 0)
                changed[insertingBefore && !atEnd ? added : 0] = keys[firstChanged];
            else if (added == 0)
            {
                var retained = keys[firstChanged];
                if (deletingWhole) retained = keys[lastChanged];
                else if (!atStart && !atEnd || change.RemovalLength <= 2 && !atStart)
                    retained = retained with { Aliases = (retained.Aliases ?? []).Concat(keys[lastChanged].Ids).Distinct().ToArray() };
                else if (atStart && !atEnd) retained = keys[lastChanged];
                changed[0] = retained;
            }
            else
            {
                changed[0] = keys[firstChanged];
                if (removed == added)
                {
                    for (int i = 1; i <= added; i++)
                    {
                        var key = keys[firstChanged + i];
                        changed[i] = key.Continuation ? key with { Continuation = false } : key;
                    }
                }
                if (!atEnd && removed != added)
                {
                    changed[added] = keys[lastChanged];
                }
            }
            next = [.. keys[..firstChanged], .. changed, .. keys[(lastChanged + 1)..]];
        }
        if (keys.SequenceEqual(next)) return;
        document.UndoStack.Push(new KeyChange(this, keys, next));
        keys = next;
    }

    private sealed class RevisionChange(BlockDocument owner, object before, object after) : IUndoableOperation
    {
        public void Undo() => owner.Revision = before;
        public void Redo() => owner.Revision = after;
    }

    private sealed class KeyChange(BlockDocument owner, BlockKey[] before, BlockKey[] after) : IUndoableOperation
    {
        public void Undo() => owner.Restore(before);
        public void Redo() => owner.Restore(after);
    }

    private void Restore(BlockKey[] snapshot)
    {
        keys = snapshot;
        blocks = null;
    }

    private List<NoteBlock> Build()
    {
        var markup = parse();
        string source = document.Text;
        var result = new List<NoteBlock>(document.LineCount);
        for (int n = 1; n <= document.LineCount; n++)
        {
            int first = n, level = 0;
            var line = document.GetLineByNumber(n);
            var text = source.AsSpan(line.Offset, line.Length);
            BlockKind kind;
            if (markup.Tables.TryGetValue(n, out var row))
            {
                kind = BlockKind.Table;
                n += row.Table.Count;
            }
            else if (markup.MathBlocks.TryGetValue(n, out int mathEnd))
            {
                kind = BlockKind.Formula;
                n = mathEnd;
            }
            else if (markup.Fences.TryGetValue(n, out int last))
            {
                kind = BlockKind.Code;
                n = last;
            }
            else if (markup.IsCodeLine(n)) kind = BlockKind.Code;
            else if (markup.Headings.TryGetValue(n, out level)) kind = BlockKind.Heading;
            else if (!text.IsEmpty && (char.IsWhiteSpace(text[0]) || char.IsDigit(text[0]) ||
                text[0] is '-' or '+' or '*') && MarkdownEditorCore.Prefix.Match(text.ToString()) is { Success: true } list &&
                list.Groups["list"].Success)
            {
                kind = list.Groups["task"].Success ? BlockKind.Task : BlockKind.List;
                level = list.Groups["indent"].Length;
            }
            else if (text.TrimStart() is ['>', ..]) kind = BlockKind.Quote;
            else if (text.Trim() is "---" or "***" or "___") kind = BlockKind.Divider;
            else if (text.Contains('\uE000') && TextNoteAttachmentCatalog.Token.IsMatch(text)) kind = BlockKind.Attachment;
            else kind = BlockKind.Paragraph;
            if (kind is not (BlockKind.Table or BlockKind.Code or BlockKind.Formula))
                while (n < keys.Length && keys[n].Continuation && !markup.Tables.ContainsKey(n+1) &&
                    !markup.Fences.ContainsKey(n+1) && !markup.MathBlocks.ContainsKey(n+1)) n++;
            result.Add(new NoteBlock(keys[first-1].Id, kind, first, n, level, line.Offset,
                n == first ? line.EndOffset : document.GetLineByNumber(n).EndOffset));
        }
        return result;
    }

    internal NoteBlock AtLine(int number)
    {
        var items = Blocks;
        int low = 0, high = items.Count - 1;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (items[mid].Last < number) low = mid + 1;
            else high = mid;
        }
        return items[low];
    }
    internal NoteBlock? Find(Guid id)
    {
        int i = Array.FindIndex(keys, key => key.Id == id || key.Aliases?.Contains(id) == true);
        return i < 0 ? null : AtLine(i + 1);
    }

    internal int SectionEnd(NoteBlock block)
    {
        if (block.Kind != BlockKind.Heading) return block.Last;
        return Blocks.FirstOrDefault(b => b.First > block.Last && b.Kind == BlockKind.Heading &&
            b.Level <= block.Level)?.First - 1 ?? document.LineCount;
    }

    private void Replace(int offset, int length, string text, BlockKey[] layout)
    {
        pending = layout;
        try { document.Replace(offset, length, text); }
        finally { pending = null; }
    }

    internal void Break(int offset, int length)
    {
        var line = document.GetLineByOffset(offset);
        int last = document.GetLineByOffset(offset + length).LineNumber;
        Replace(offset, length, TextUtilities.GetNewLineFromDocument(document, line.LineNumber),
            [.. keys[..line.LineNumber], new BlockKey(Guid.NewGuid(), Continuation: true), .. keys[last..]]);
    }

    internal void Duplicate(NoteBlock block)
    {
        string newline = TextUtilities.GetNewLineFromDocument(document, block.Last);
        var copy = keys[(block.First - 1)..block.Last].Select(k => new BlockKey(Guid.NewGuid(), Continuation: k.Continuation));
        Replace(block.End, 0, newline + document.GetText(block.Start, block.Length),
            [.. keys[..block.Last], .. copy, .. keys[block.Last..]]);
    }

    internal void Remove(NoteBlock block)
    {
        if (block.First == 1 && block.Last == keys.Length)
        {
            if (document.TextLength > 0) Replace(0, document.TextLength, "", [new BlockKey(Guid.NewGuid())]);
            return;
        }
        int start = block.Last < keys.Length ? block.Start : document.GetLineByNumber(block.First - 1).EndOffset;
        int end = block.Last < keys.Length ? document.GetLineByNumber(block.Last + 1).Offset : block.End;
        Replace(start, end - start, "", [.. keys[..(block.First - 1)], .. keys[block.Last..]]);
    }

    internal void Append(string text, BlockKey[] incoming)
    {
        if (document.TextLength == 0)
        {
            Replace(0, 0, text, incoming);
            return;
        }
        string newline = TextUtilities.GetNewLineFromDocument(document, keys.Length);
        if (document.Lines[^1].Length == 0)
            Replace(document.TextLength, 0, newline + text, [.. keys, .. incoming]);
        else
            Replace(document.TextLength, 0, newline + newline + text,
                [.. keys, new BlockKey(Guid.NewGuid()), .. incoming]);
    }

    internal void Move(NoteBlock source, NoteBlock destination)
    {
        if (source == destination) return;
        bool down = source.First < destination.First;
        int first = Math.Min(source.First, destination.First);
        int last = Math.Max(source.Last, destination.Last);
        int split = down ? source.Last : source.First - 1;
        var a = document.GetLineByNumber(first);
        var c = document.GetLineByNumber(last);
        // Keep separators in their original slots. Otherwise two adjacent empty
        // lines with CR and LF separators could turn into one CRLF line.
        var ordered = Enumerable.Range(split + 1, last - split).Concat(Enumerable.Range(first, split - first + 1));
        var reordered = new StringBuilder();
        var delimiter = a;
        foreach (int number in ordered)
        {
            reordered.Append(document.GetText(document.GetLineByNumber(number)));
            if (delimiter != c)
            {
                string separator = document.GetText(delimiter.EndOffset, delimiter.DelimiterLength);
                reordered.Append(separator == "\r" ? "\r\n" : separator);
                delimiter = delimiter.NextLine!;
            }
        }
        Replace(a.Offset, c.EndOffset - a.Offset, reordered.ToString(),
            [.. keys[..(first - 1)], .. keys[split..last], .. keys[(first - 1)..split], .. keys[last..]]);
    }
}
