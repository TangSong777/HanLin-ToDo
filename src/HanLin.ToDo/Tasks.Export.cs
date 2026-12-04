using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using IOPath = System.IO.Path;

namespace HanLin.ToDo;

internal sealed partial class TaskFile
{
    public void ExportMarkdown(string destination, string heading, IReadOnlyList<TodoItem> items)
    {
        destination = IOPath.GetFullPath(destination);
        string exportDirectory = IOPath.GetDirectoryName(destination)!;
        string workspace = ResolveDirectory(Workspace);

        void ProtectWorkspace()
        {
            string output = IOPath.Combine(ResolveDirectory(exportDirectory), IOPath.GetFileName(destination));
            string relative = IOPath.GetRelativePath(workspace, output);
            string[] protectedFiles = [IOPath.GetFileName(Path), IOPath.GetRelativePath(Workspace, ArchivePath),
                IOPath.GetRelativePath(Workspace, JournalPath)];
            string attachmentFolder = AttachmentStore.FolderName + IOPath.DirectorySeparatorChar;
            string archivedAttachments = AttachmentStore.ArchiveFolderName + IOPath.DirectorySeparatorChar + attachmentFolder;
            if (protectedFiles.Contains(relative, StringComparer.OrdinalIgnoreCase) ||
                relative.StartsWith(attachmentFolder, StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith(archivedAttachments, StringComparison.OrdinalIgnoreCase))
                throw new WorkspaceAttachmentException("请选择其他导出位置，以免覆盖任务、归档或附件。");
        }

        ProtectWorkspace();
        var markdown = new StringBuilder().Append("# ").AppendLine(heading).AppendLine();
        foreach (var item in items)
        {
            markdown.Append(item.Done ? "- [x] " : "- [ ] ").Append(item.Title);
            if (item.Due is { } due)
                markdown.Append(" 📅 ").Append(due.ToFileText());
            if (item.Details.Tags is { Length: > 0 } tags)
                markdown.Append(" #").AppendJoin(" #", tags);
            markdown.AppendLine();
            foreach (var step in item.Details.Steps ?? [])
                markdown.Append(step.Done ? "  - [x] " : "  - [ ] ").AppendLine(step.Title);
            foreach (var info in item.Details.Info ?? [])
            {
                if (info is null || string.IsNullOrWhiteSpace(info.Name))
                    continue;
                markdown.Append("  - **").Append(EscapeMarkdown(info.Name.ReplaceLineEndings(" "))).AppendLine("**");
                foreach (string line in (info.Value ?? "").ReplaceLineEndings("\n").Split('\n'))
                    markdown.Append("    > ").AppendLine(EscapeMarkdown(line));
            }
            if (item.Details.Memo is { } memo)
                foreach (string line in memo.ReplaceLineEndings("\n").Split('\n'))
                    markdown.Append("  > ").AppendLine(line);
            foreach (string link in item.Details.Attachments ?? [])
                markdown.Append("  - ").AppendLine(link);
            foreach (var file in item.Details.Files ?? [])
            {
                string name = EscapeMarkdown(file.Name.ReplaceLineEndings(" "));
                if (AttachmentStore.ResolvedPath(Workspace, file) is not { } target)
                {
                    markdown.Append("  - ").AppendLine(name);
                    continue;
                }
                string path = IOPath.GetRelativePath(exportDirectory, target);
                string url = IOPath.IsPathFullyQualified(path) ? new Uri(path).AbsoluteUri :
                    string.Join("/", path.Split(IOPath.DirectorySeparatorChar).Select(Uri.EscapeDataString));
                markdown.Append("  - [").Append(name).Append("](").Append(url).AppendLine(")");
            }
        }
        AtomicFile.Write(destination, markdown.ToString(), ProtectWorkspace);
    }

    private static string ResolveDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Parent is not { } parent)
            return directory.FullName;
        var entry = new DirectoryInfo(IOPath.Combine(ResolveDirectory(parent.FullName), directory.Name));
        return entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? entry.FullName;
    }

    private static string EscapeMarkdown(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            if (character is '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '#' or '&')
                escaped.Append('\\');
            escaped.Append(character);
        }
        return escaped.ToString();
    }
}
