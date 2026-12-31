using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using IOPath = System.IO.Path;

namespace HanLin.ToDo;

internal sealed partial class TaskFile
{
    internal const string ArchiveFileName = "已完成.md";
    internal const string JournalFileName = ".待办归档事务.json";
    private string Workspace => IOPath.GetDirectoryName(Path)!;
    internal string ArchiveDirectory => IOPath.Combine(Workspace, AttachmentStore.ArchiveFolderName);
    private string ArchivePath => IOPath.Combine(ArchiveDirectory, ArchiveFileName);
    private string JournalPath => IOPath.Combine(ArchiveDirectory, JournalFileName);
    private string? cachedArchive;
    private (DateTime Stamp, long Length)? cachedArchiveStamp;
    private int archiveReads;

    private sealed record TaskDocuments(string Active, string Archived)
    {
        public string Combined => Active.Length == 0 || Active.EndsWith('\n') || Archived.Length == 0
            ? Active + Archived : Active + "\r\n" + Archived;
    }

    private sealed record AttachmentMove(TodoFile From, TodoFile To);
    private sealed record ArchiveWrite(TaskDocuments Before, TaskDocuments After, AttachmentMove[] Moves);

    private FileStream LockWorkspace()
    {
        var fileLock = new FileStream(IOPath.Combine(Workspace, ".todo-write.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        try
        {
            AttachmentStore.CheckArchiveEntry(ArchiveDirectory, FileAttributes.Directory);
            AttachmentStore.CheckArchiveEntry(ArchivePath);
            AttachmentStore.CheckArchiveEntry(JournalPath);
            return fileLock;
        }
        catch
        {
            fileLock.Dispose();
            throw;
        }
    }

    private TaskDocuments ReadFiles() => new(ReadText(Path), ReadArchive());

    // 已完成文件只在归档或重开任务时变化；按时间戳与长度复用上一次读取，避免每次勾选都重读整份归档。
    private string ReadArchive()
    {
        // 定期强制重读，避免外部编辑器在时间戳与长度都不变时改内容。
        bool refresh = ++archiveReads >= 30;
        var stamp = GetFileStamp(ArchivePath);
        if (!refresh && cachedArchive is not null && stamp == cachedArchiveStamp)
            return cachedArchive;
        string text = ReadText(ArchivePath);
        cachedArchive = text;
        cachedArchiveStamp = stamp;
        archiveReads = 0;
        return text;
    }

    private void InvalidateArchiveCache()
    {
        cachedArchive = null;
        cachedArchiveStamp = null;
    }

    public TodoSnapshot ReadAndArchive(TodoSnapshot? known = null)
    {
        using var fileLock = LockWorkspace();
        RecoverPendingWrite();
        var files = ReadFiles();
        string text = files.Combined;
        var snapshot = known?.Text == text ? known : Parse(text);
        // The optional separator in Combined contains no tasks. A task's start
        // offset tells us which file it came from without matching both files again.
        foreach (var item in snapshot.Items)
            if (item.Done != (item.Offset >= files.Active.Length))
                return SavePartition(files, text);
        return snapshot;
    }

    public void SeedFrom(string source)
    {
        if (File.Exists(Path) || File.Exists(ArchivePath) ||
            (!File.Exists(source) && !File.Exists(IOPath.Combine(IOPath.GetDirectoryName(source)!,
                AttachmentStore.ArchiveFolderName, ArchiveFileName))))
            return;
        var snapshot = new TaskFile(source).Read();
        using var fileLock = LockWorkspace();
        RecoverPendingWrite();
        if (File.Exists(Path) || File.Exists(ArchivePath))
            return;
        AttachmentStore.CopyWorkspaceReferences(IOPath.GetDirectoryName(source)!, Workspace, snapshot);
        SavePartition(new("", ""), snapshot.Text);
        EnsureExists();
    }

    private TodoSnapshot Write(string before, string after)
    {
        using var fileLock = LockWorkspace();
        RecoverPendingWrite();
        var files = ReadFiles();
        if (files.Combined != before)
            throw new IOException("任务文件刚刚被外部编辑，请重试。");
        return before == after ? Parse(before) : SavePartition(files, after);
    }

    private TodoSnapshot SavePartition(TaskDocuments before, string text)
    {
        var snapshot = Parse(text);
        var moves = PlanAttachmentMoves(snapshot);
        var after = Partition(snapshot, moves);
        if (before == after)
            return Parse(after.Combined);

        bool needsJournal = before.Archived != after.Archived || moves.Count != 0;
        void CheckUnchanged()
        {
            // Verify actual archive bytes before publishing a recovery journal.
            // A same-size replacement can arrive before the watcher is dispatched.
            if (needsJournal) InvalidateArchiveCache();
            if (ReadFiles() != before)
                throw new IOException("任务文件刚刚被外部编辑，请重试。");
        }

        if (!needsJournal)
        {
            TaskBackups.Keep(Path);
            AtomicFile.Write(Path, after.Active, CheckUnchanged);
        }
        else
        {
            Directory.CreateDirectory(ArchiveDirectory);
            var transaction = new ArchiveWrite(before, after, moves.Values.ToArray());
            AtomicFile.Write(JournalPath, JsonSerializer.Serialize(transaction), CheckUnchanged);
            ApplyArchiveWrite(transaction);
        }
        return Parse(after.Combined);
    }

    private Dictionary<string, AttachmentMove> PlanAttachmentMoves(TodoSnapshot snapshot)
    {
        var referenced = AttachmentLinks(snapshot)
            .Select(file => AttachmentStore.ResolvedPath(Workspace, file))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moves = new Dictionary<string, AttachmentMove>(StringComparer.OrdinalIgnoreCase);
        var groups = snapshot.Items.SelectMany(item => (item.Details.Files ?? [])
            .Select(file => (File: file, item.Done)))
            .GroupBy(link => AttachmentStore.ResolvedPath(Workspace, link.File), StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var file = group.First().File;
            bool archived = group.Any(link => link.Done);
            if (AttachmentStore.ArchiveSource(Workspace, file, archived) is not { } source)
                continue;
            string target = AttachmentStore.StageArchiveCopy(Workspace, source, archived, referenced);
            var from = file with { RelativePath = IOPath.GetRelativePath(Workspace, source) };
            var to = file with { RelativePath = IOPath.GetRelativePath(Workspace, target) };
            moves.Add(source, new(from, to));
            referenced.Add(target);
        }
        return moves;
    }

    private TaskDocuments Partition(TodoSnapshot snapshot, Dictionary<string, AttachmentMove> moves)
    {
        string Rewrite(TodoItem item)
        {
            var files = item.Details.Files;
            if (moves.Count == 0 || files is null)
                return item.Line;
            var updated = files.Select(file =>
                AttachmentStore.ResolvedPath(Workspace, file) is { } path && moves.TryGetValue(path, out var move)
                    ? file with { RelativePath = move.To.RelativePath } : file).ToArray();
            return updated.SequenceEqual(files) ? item.Line :
                item.Line[..item.ContentEnd] + SerializeDetails(item.Details with { Files = updated });
        }

        var active = new StringBuilder();
        var archived = new StringBuilder();
        string text = snapshot.Text;
        int offset = 0;
        foreach (var item in snapshot.Items)
        {
            active.Append(text, offset, item.Offset - offset);
            int lineEnd = item.Offset + item.Line.Length;
            offset = lineEnd;
            if (offset < text.Length && text[offset] == '\r') ++offset;
            if (offset < text.Length && text[offset] == '\n') ++offset;
            var destination = item.Done ? archived : active;
            destination.Append(Rewrite(item));
            if (lineEnd < offset)
                destination.Append(text, lineEnd, offset - lineEnd);
            else if (item.Done)
                destination.Append("\r\n");
        }
        active.Append(text, offset, text.Length - offset);
        string activeText = active.ToString();

        if (moves.Count != 0)
        {
            var deleted = snapshot.Catalog.Deleted.Select(entry =>
                ParseItem(MarkdownTask().Match(entry.Line)) is { } item ? entry with { Line = Rewrite(item) } : entry).ToArray();
            if (!deleted.SequenceEqual(snapshot.Catalog.Deleted))
                activeText = PutCatalog(activeText, snapshot.Catalog with { Deleted = deleted });
        }
        return new(activeText, archived.ToString());
    }

    private void RecoverPendingWrite()
    {
        string pending = ReadText(JournalPath);
        if (pending.Length == 0)
            return;
        var transaction = Deserialize<ArchiveWrite>(pending)
            ?? throw new IOException("无法读取待办归档事务。");
        InvalidateArchiveCache();
        ApplyArchiveWrite(transaction);
    }

    private void ApplyArchiveWrite(ArchiveWrite transaction)
    {
        var (before, after, moves) = transaction;
        var current = ReadFiles();
        if ((current.Active != before.Active && current.Active != after.Active) ||
            (current.Archived != before.Archived && current.Archived != after.Archived))
            throw new IOException("待办归档期间文件被外部修改，已保留任务和附件。");
        if (moves.Any(move => AttachmentStore.ManagedCopy(Workspace, move.To) is null))
            throw new IOException("归档附件副本不可用，原有文件已保留。");

        void Replace(string path, string previous, string next)
        {
            if (previous != next)
            {
                TaskBackups.Keep(path);
                AtomicFile.Write(path, next, () =>
                {
                    if (ReadText(path) != previous)
                        throw new IOException("待办归档期间文件被外部修改，已保留任务和附件。");
                });
            }
        }

        Replace(ArchivePath, current.Archived, after.Archived);
        Replace(Path, current.Active, after.Active);
        InvalidateArchiveCache();
        if (ReadFiles() != after)
            throw new IOException("待办归档期间文件被外部修改，已保留任务和附件。");
        foreach (var move in moves)
            AttachmentStore.RemoveMovedCopy(Workspace, move.From, move.To);
        File.Delete(JournalPath);
    }
}
