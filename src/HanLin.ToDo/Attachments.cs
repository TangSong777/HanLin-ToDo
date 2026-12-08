using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace HanLin.ToDo;

// 附件副本保存在工作目录内，原文件移动或删除后副本仍在。
internal sealed record TodoFile
{
    public string Name { get; init; } = "";
    public string RelativePath { get; init; } = "";
    public string? OriginalPath { get; init; }
    public long Size { get; init; }
    public DateTime Added { get; init; }
}

internal sealed class WorkspaceAttachmentException(string message) : IOException(message);
internal sealed class AttachmentTooLargeException(string message) : IOException(message);

internal static class AttachmentStore
{
    public const string FolderName = "Attachments";
    public const string ArchiveFolderName = "归档";
    public const long MaxFileSize = 200L * 1024 * 1024;

    public static string Root(string directory) => Path.Combine(directory, FolderName);
    private static string ArchiveRoot(string directory) => Root(Path.Combine(directory, ArchiveFolderName));

    private static bool IsInside(string root, string path) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static string FullPath(string directory, TodoFile file)
    {
        string relative = file.RelativePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.IsPathFullyQualified(relative) ? relative : Path.Combine(directory, relative);
    }

    public static bool Exists(string directory, TodoFile file) => File.Exists(FullPath(directory, file));

    public static void CopyWorkspaceReferences(string source, string destination, TodoSnapshot snapshot)
    {
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var copies = TaskFile.AttachmentLinks(snapshot)
            .Where(file => file is not null && !string.IsNullOrEmpty(file.RelativePath) &&
                !Path.IsPathRooted(file.RelativePath))
            .Select(file => ManagedCopy(source, file))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => (Source: new FileInfo(path), Target: Path.Combine(destination, Path.GetRelativePath(source, path))))
            .ToArray();

        foreach (var (file, target) in copies)
            CheckWorkspaceDestination(destination, file, target);

        foreach (var (file, target) in copies)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (CheckWorkspaceDestination(destination, file, target))
                continue;
            AtomicFile.CopyIfMissing(file.FullName, target);
            if (!CheckWorkspaceDestination(destination, file, target))
                throw new WorkspaceAttachmentException($"附件副本无法复制：{file.Name}");
        }
    }

    private static bool CheckWorkspaceDestination(string root, FileInfo source, string path)
    {
        // Managed attachments may be in subfolders. Keep the copy inside the destination
        // even if an existing Attachments folder or child is a Windows junction.
        for (string? parent = Path.GetDirectoryName(path); parent is not null &&
             !string.Equals(parent, root, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent))
        {
            if (GetExistingAttributes(parent) is { } attributes &&
                (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new WorkspaceAttachmentException("附件目录已被其他文件占用或指向外部位置。");
        }
        if (GetExistingAttributes(path) is not { } entry)
            return false;
        if ((entry & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            !SameFileContents(path, source))
            throw new WorkspaceAttachmentException($"新工作目录已有同名且内容不同的附件：{source.Name}");
        return true;
    }

    private static FileAttributes? GetExistingAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public static void CheckArchiveEntry(string path, FileAttributes expected = 0)
    {
        if (GetExistingAttributes(path) is { } attributes &&
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != expected)
            throw new WorkspaceAttachmentException("归档位置已被其他文件占用或指向外部位置。");
    }

    public static string? ManagedCopy(string directory, TodoFile file)
    {
        try
        {
            string workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string path = Path.GetFullPath(FullPath(directory, file));
            if ((!IsInside(Root(workspace), path) && !IsInside(ArchiveRoot(workspace), path)) || !File.Exists(path))
                return null;
            for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return null;
                if (string.Equals(Path.GetDirectoryName(current), workspace, StringComparison.OrdinalIgnoreCase))
                    return path;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static string? ArchiveSource(string directory, TodoFile file, bool archived)
    {
        string workspace = Path.GetFullPath(directory);
        string sourceRoot = archived ? Root(workspace) : ArchiveRoot(workspace);
        string? path = ResolvedPath(workspace, file);
        return path is not null && IsInside(sourceRoot, path) ? ManagedCopy(workspace, file) : null;
    }

    public static string StageArchiveCopy(string directory, string sourcePath, bool archived, ISet<string> referenced)
    {
        string workspace = Path.GetFullPath(directory);
        string root = archived ? ArchiveRoot(workspace) : Root(workspace);
        CheckArchiveEntry(root, FileAttributes.Directory);
        var source = new FileInfo(sourcePath);
        string name = Path.GetFileNameWithoutExtension(source.Name);
        string extension = source.Extension;
        for (int index = 1; ; index++)
        {
            string target = Path.Combine(root, index == 1 ? source.Name : $"{name} ({index}){extension}");
            if (referenced.Contains(target) || Directory.Exists(target) ||
                (File.Exists(target) && !SameFileContents(target, source)))
                continue;
            bool exists = CheckWorkspaceDestination(workspace, source, target);
            if (!exists)
            {
                Directory.CreateDirectory(root);
                AtomicFile.CopyIfMissing(sourcePath, target);
                if (!CheckWorkspaceDestination(workspace, source, target))
                    throw new WorkspaceAttachmentException($"附件副本无法复制：{source.Name}");
            }
            return target;
        }
    }

    public static void RemoveMovedCopy(string directory, TodoFile previous, TodoFile current)
    {
        try
        {
            string? source = ManagedCopy(directory, previous);
            string? target = ManagedCopy(directory, current);
            if (source is not null && target is not null &&
                !string.Equals(source, target, StringComparison.OrdinalIgnoreCase) &&
                SameFileContents(target, new FileInfo(source)))
                File.Delete(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An open file can be kept safely after its references were moved.
        }
    }

    public static TodoFile Import(string directory, string source, TodoSnapshot? snapshot = null)
    {
        var info = new FileInfo(source);
        if (!info.Exists)
            throw new FileNotFoundException("找不到文件。", source);
        if (info.Length > MaxFileSize)
            throw new AttachmentTooLargeException("文件超过 200 MB，未添加。");
        string folder = Root(directory);
        Directory.CreateDirectory(folder);
        var known = TaskFile.AttachmentLinks(snapshot ?? TaskLocation.FileIn(directory).Read())
            .Where(link => string.Equals(link.OriginalPath, info.FullName, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(link => link.RelativePath, StringComparer.OrdinalIgnoreCase);
        string? target = known.Select(link => ManagedCopy(directory, link))
            .FirstOrDefault(path => path is not null && SameFileContents(path, info));
        target ??= Target(folder, info);
        return new TodoFile
        {
            Name = Path.GetFileName(target),
            RelativePath = Path.GetRelativePath(directory, target),
            OriginalPath = info.FullName,
            Size = info.Length,
            Added = DateTime.Now
        };
    }

    // 没有被任何任务（含回收站、已完成归档）引用的附件副本；在设置页手动清理时删除。
    public static string[] Orphans(string directory, TodoSnapshot snapshot)
    {
        var referenced = TaskFile.AttachmentLinks(snapshot)
            .Select(file => ResolvedPath(directory, file))
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };
        // 归档附件位于 Attachments\归档 下，已经包含在 Root 的递归范围里，无需再扫一次。
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string root = Root(directory);
        if (Directory.Exists(root))
        {
            foreach (string path in Directory.EnumerateFiles(root, "*", options))
            {
                string full = Path.GetFullPath(path);
                if (!referenced.Contains(full))
                    found.Add(full);
            }
        }
        return [.. found];
    }

    private static string Target(string folder, FileInfo source)
    {
        string first = Path.Combine(folder, source.Name);
        if (!File.Exists(first))
        {
            File.Copy(source.FullName, first, overwrite: false);
            return first;
        }
        if (SameFileContents(first, source))
            return first;
        string stem = Path.GetFileNameWithoutExtension(source.Name);
        string extension = Path.GetExtension(source.Name);
        for (int index = 2; index < 1000; index++)
        {
            string candidate = Path.Combine(folder, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate))
            {
                File.Copy(source.FullName, candidate, overwrite: false);
                return candidate;
            }
            if (SameFileContents(candidate, source))
                return candidate;
        }
        string fallback = Path.Combine(folder, $"{stem} ({Guid.NewGuid():N}){extension}");
        File.Copy(source.FullName, fallback, overwrite: false);
        return fallback;
    }

    public static bool IsSameCopy(string directory, TodoFile file, string path) =>
        string.Equals(ResolvedPath(directory, file), path, StringComparison.OrdinalIgnoreCase);

    public static string? ResolvedPath(string directory, TodoFile file)
    {
        try
        {
            return Path.GetFullPath(FullPath(directory, file));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static bool SameFileContents(string path, FileInfo source)
    {
        if (string.Equals(source.FullName, path, StringComparison.OrdinalIgnoreCase))
            return true;
        if (new FileInfo(path).Length != source.Length)
            return false;
        using var a = source.OpenRead();
        using var b = File.OpenRead(path);
        return SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b));
    }

    public static void DeleteCopy(string directory, TodoFile file)
    {
        string path = FullPath(directory, file);
        try
        {
            // 改名后的旧副本也走系统回收站，误删或改名后仍能找回。
            if (!RecycleBin.Delete(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 副本被占用时保留文件，只解除记录。
        }
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes.ToString(CultureInfo.InvariantCulture) + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        < 1024L * 1024 * 1024 => (bytes / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / (1024.0 * 1024 * 1024)).ToString("0.##", CultureInfo.InvariantCulture) + " GB"
    };
}
