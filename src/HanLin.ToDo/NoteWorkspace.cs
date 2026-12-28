using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ICSharpCode.AvalonEdit.Document;

namespace HanLin.ToDo;

internal readonly record struct NoteTarget(Guid Document, Guid Block = default, bool Task = false)
{
    internal string Url => Task ? $"hanlin://todo/task/{Document:N}" :
        $"hanlin://todo/note/{Document:N}" + (Block == default ? "" : $"/{Block:N}");

    internal static bool TryParse(string? url, out NoteTarget target)
    {
        target = default;
        if (url == null || !url.StartsWith("hanlin://todo/", StringComparison.OrdinalIgnoreCase)) return false;
        string[] fields = url.Split('?')[0].Split('/');
        if (fields.Length is not (5 or 6) || !Guid.TryParseExact(fields[4], "N", out var doc) ||
            doc == default || fields[3] is not ("note" or "task")) return false;
        Guid block = default;
        if (fields.Length == 6 && (fields[3] == "task" || !Guid.TryParseExact(fields[5], "N", out block) || block == default))
            return false;
        target = new NoteTarget(doc, block, fields[3] == "task");
        return true;
    }

    internal string Markdown(string label, string mode = "") =>
        $"[{NoteLink.Escape(label.ReplaceLineEndings(" "))}]({Url}{mode})";
}

internal sealed record NoteResult(NoteTarget Target, string Label, string Context, string Preview)
{
    internal string Markdown => Target.Markdown(Label);
}

internal sealed class NoteWorkspace
{
    private sealed record Index(NoteResult Document, NoteResult[] Blocks,
        Dictionary<Guid, NoteResult> Lookup, (NoteResult Source, NoteTarget Target)[] Links);
    private readonly Dictionary<Guid, Index> notes = new();
    private readonly Dictionary<Guid, NoteResult> tasks = new();
    internal event Action<Guid>? Changed;
    internal Func<NoteTarget, bool>? Navigate { get; set; }
    internal Func<Guid, TextNoteView?>? OpenEditor { get; set; }
    internal Func<string, NoteResult?>? AddTask { get; set; }

    internal void Load(Guid id, TextNoteState state)
    {
        var catalog = new TextNoteAttachmentCatalog();
        var content = TextNoteView.ReadContent(state.Content, state.Rtf);
        var text = new TextDocument(TextNoteContentCodec.Load(content, catalog.Add));
        var markup = new NoteMarkup(text);
        var model = new BlockDocument(text, id, state.BlockKeys, () => markup, content);
        Update(id, new TextNoteInfo(state.Title, state.Date!.Value, state.Archive), model, text, catalog, markup);
    }

    internal void Update(Guid id, TextNoteInfo info, BlockDocument model, TextDocument text,
        TextNoteAttachmentCatalog catalog, NoteMarkup markup)
    {
        string location = $"{info.Date:yyyy.MM.dd} · {info.Archive ?? "未归档"}";
        string heading = "";
        notes.TryGetValue(id, out var previous);
        var entries = new List<NoteResult>();
        var lookup = new Dictionary<Guid, NoteResult>();
        var edges = new List<(NoteResult, NoteTarget)>();
        int linkIndex = 0;
        foreach (var block in model.Blocks)
        {
            List<NoteTarget>? targets = null;
            string value = text.GetText(block.Start, block.Length);
            int first = linkIndex;
            while (linkIndex < markup.Links.Count && markup.Links[linkIndex].Span.Start < block.End) linkIndex++;
            for (int i = linkIndex - 1; i >= first; i--)
            {
                var link = markup.Links[i];
                if (link.Span.Start < block.Start || link.Span.End >= block.End) continue;
                if (NoteTarget.TryParse(link.Url, out var target)) (targets ??= []).Add(target);
                value = value.Remove(link.Span.Start - block.Start, link.Span.Length)
                    .Insert(link.Span.Start - block.Start, NoteLink.Label(link));
            }
            if (value.Contains('\uE000'))
                value = TextNoteAttachmentCatalog.Token.Replace(value, match =>
                    catalog.TryGet(match.Value, out var part) ? part.Text : "");
            if (block.Kind is BlockKind.Task or BlockKind.Heading or BlockKind.List or BlockKind.Quote)
                value = Regex.Replace(value, @"^\s*(?:#{1,6}|>|[-*+]|\d+[.)])\s+(?:\[[ xX]\]\s+)?", "");
            value = value.Trim();
            string label = Compact(value);
            if (block.Kind == BlockKind.Heading) heading = label;
            string context = info.Title + (heading == "" || label == heading ? "" : " › " + heading);
            var prior = previous?.Lookup.GetValueOrDefault(block.Id);
            var entry = prior != null && prior.Target.Block == block.Id && prior.Context == context && prior.Preview == value
                ? prior : new NoteResult(new(id, block.Id), label.Length == 0 ? "空段落" : label, context, value);
            if (value.Length > 0) entries.Add(entry);
            for (int n = block.First; n <= block.Last; n++)
                foreach (var key in model.Keys[n-1].Ids)
                    lookup.TryAdd(key, entry);
            if (targets != null)
                foreach (var target in targets.Distinct()) edges.Add((entry, target));
        }
        var doc = new NoteResult(new(id), info.Title, location,
            string.Join("\n", entries.Take(8).Select(item => item.Preview)));
        notes[id] = new Index(doc, entries.ToArray(), lookup, edges.ToArray());
        Changed?.Invoke(id);
    }

    internal static string Compact(string value)
    {
        var line = value.ReplaceLineEndings(" ").Trim();
        if (line.Length <= 64) return line;
        int end = char.IsHighSurrogate(line[63]) ? 63 : 64;
        return line[..end] + "…";
    }

    internal void Remove(Guid id)
    {
        notes.Remove(id);
        Changed?.Invoke(id);
    }

    internal void SetTasks(TodoSnapshot snapshot)
    {
        tasks.Clear();
        foreach (var item in snapshot.Items)
            if (Guid.TryParse(item.Details.Id, out var id))
                tasks.TryAdd(id, new NoteResult(new NoteTarget(id, Task: true), item.Title,
                    item.Done ? "已完成" : "待办", item.Title + "\n" + item.Details.Memo));
        Changed?.Invoke(Guid.Empty);
    }

    internal string ReferenceLabel(string? url, string fallback) =>
        NoteTarget.TryParse(url, out var target) && !url!.EndsWith("?fixed", StringComparison.Ordinal)
            ? Resolve(target)?.Label ?? fallback : fallback;

    internal bool DependsOn(NoteTarget target, Guid changed)
    {
        if (target.Task) return changed == Guid.Empty;
        if (target.Document == changed) return true;
        if (target.Block == default) return false;
        var resolved = Resolve(target);
        return resolved == null || resolved.Target.Document == changed;
    }

    internal NoteResult? Resolve(NoteTarget target)
    {
        if (target.Task) return tasks.GetValueOrDefault(target.Document);
        var note = notes.GetValueOrDefault(target.Document);
        if (target.Block == default) return note?.Document;
        if (note?.Lookup.TryGetValue(target.Block, out var local) == true) return local;
        // Block identities survive a move even if the source document is later deleted.
        foreach (var other in notes.Values)
            if (other.Lookup.TryGetValue(target.Block, out var moved)) return moved;
        return null;
    }

    internal IEnumerable<NoteResult> Search(string query, bool blocks)
    {
        var results = blocks ? notes.Values.SelectMany(note => note.Blocks).Concat(tasks.Values)
            : notes.Values.Select(note => note.Document);
        return results.Where(result => result.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                result.Context.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                result.Preview.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(result => result.Label.StartsWith(query, StringComparison.OrdinalIgnoreCase));
    }

    internal IEnumerable<NoteResult> Backlinks(Guid id, bool task = false) => notes.Values.SelectMany(note => note.Links)
        .Where(edge => edge.Target.Task == task && (Resolve(edge.Target)?.Target.Document ?? edge.Target.Document) == id).Select(edge => edge.Source).Distinct();
}
