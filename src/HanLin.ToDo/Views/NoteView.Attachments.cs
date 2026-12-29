using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal sealed partial class NoteView
{
    private const int AttachmentLimit = 50;
    private readonly SemaphoreSlim attachmentImportGate = new(1, 1);
    private Border? attachmentHover;
    private DispatcherOperation? attachmentLeave;
    public Func<TodoFile, string, string?>? AttachmentRenameRequested { get; set; }

    private void AddInlineAttachments(StackPanel content, TodoFile[] files, string[] links)
    {
        var title = Label("附件", 11, "MutedBrush");
        title.Margin = new Thickness(0, content.Children.Count > 0 ? 8 : 0, 0, 2);
        content.Children.Add(title);
        foreach (var file in files)
            AddFile(file.Name, AttachmentStore.FullPath(Workspace, file));
        foreach (string link in links)
        {
            bool web = TaskDetailsEditor.TryMakeLink(link, out string address);
            AddFile(web ? link : System.IO.Path.GetFileName(link), web ? address : link, web);
        }

        void AddFile(string name, string path, bool web = false)
        {
            bool exists = web || File.Exists(path);
            var label = Ui.Text(name, TypeSizes.Secondary, exists ? "InkBrush" : "OverdueBrush");
            label.TextWrapping = TextWrapping.Wrap;
            var glyph = Ui.Glyph("paperclip");
            glyph.Width = glyph.Height = 11;
            glyph.Margin = new Thickness(0, 0, 5, 0);
            var caption = new DockPanel();
            DockPanel.SetDock(glyph, Dock.Left);
            caption.Children.Add(glyph);
            caption.Children.Add(label);

            var button = Ui.Button("打开附件 " + name, () => OpenAttachment(path, name, web));
            button.Content = caption;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(2, 2, 3, 2);
            button.MinHeight = 24;
            button.ToolTip = exists ? name : name + "\n找不到附件";
            button.Cursor = Cursors.Hand;
            content.Children.Add(button);
        }
    }

    private void AddAttachmentMenuItems(ContextMenu menu, TodoItem item)
    {
        var files = item.Details.Files ?? [];
        foreach (var file in files)
            menu.Items.Add(BuildAttachmentEntry(item, file, menu));
        if (files.Length > 0)
        {
            menu.Items.Add(Menu("在文件夹中显示", () => RevealAttachments(files), icon: "search"));
            var filesMenu = MenuBranch("文件操作", "dots");
            filesMenu.Items.Add(Menu("复制文件路径", () => CopyAttachmentPaths(files), icon: "copy"));
            filesMenu.Items.Add(Menu("重新定位…", () => RelocateAttachment(item), icon: "pencil"));
            menu.Items.Add(filesMenu);
        }
        menu.Items.Add(Menu("添加附件…", () => BrowseAttachments(item), icon: "plus"));
        if (files.Length == 0)
            return;
        var remove = Menu("移除全部附件…", () => RemoveAttachments(item), icon: "trash");
        remove.SetResourceReference(Control.ForegroundProperty, "OverdueBrush");
        menu.Items.Add(remove);
    }

    // 附件行右侧自带删除按钮：只移除这一条，且先弹自绘确认框。
    private MenuItem BuildAttachmentEntry(TodoItem item, TodoFile file, ContextMenu menu)
    {
        string path = AttachmentStore.FullPath(Workspace, file);
        bool exists = File.Exists(path);
        string name = file.Name;

        var label = Ui.Text(name, 13);
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.ToolTip = name + "\n右键或按 F2 重命名";
        if (!exists)
            label.SetResourceReference(TextBlock.ForegroundProperty, "OverdueBrush");

        void RequestRemoval()
        {
            menu.IsOpen = false;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => RemoveAttachment(item, file)));
        }
        void RequestRename()
        {
            menu.IsOpen = false;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (AttachmentRenameRequested is { } rename &&
                    ConfirmDialog.Rename(Window.GetWindow(this), name, value => rename(file, value)))
                    ShowNotice("已更新附件名称。");
            }));
        }
        var close = Ui.Button("移除附件（Delete）", RequestRemoval, "close");
        close.Width = close.Height = close.MinHeight = 28;
        close.Focusable = false;
        close.Cursor = Cursors.Hand;
        close.Tag = "Danger";
        close.Margin = new Thickness(4, 0, 0, 0);
        var closeIcon = (System.Windows.Shapes.Path)close.Content;
        closeIcon.Width = closeIcon.Height = 11;
        closeIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "OverdueBrush");
        AutomationProperties.SetName(close, "移除附件 " + name);

        MenuItem entry = new()
        {
            Header = label,
            Icon = Ui.Glyph("file"),
            Tag = close,
            Style = (Style)Application.Current.FindResource("SoftMenuItem")
        };
        if (!exists && entry.Icon is System.Windows.Shapes.Path missing)
            missing.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "OverdueBrush");
        entry.Click += (_, _) =>
        {
            if (File.Exists(path))
                OpenAttachment(path, name);
            else
                ShowNotice("找不到 " + name);
        };
        entry.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Delete)
            {
                args.Handled = true;
                RequestRemoval();
            }
            else if (args.Key == Key.F2)
            {
                args.Handled = true;
                RequestRename();
            }
        };
        entry.PreviewMouseRightButtonUp += (_, args) =>
        {
            if (close.IsMouseOver)
                return;
            args.Handled = true;
            RequestRename();
        };
        AutomationProperties.SetName(entry, name);
        return entry;
    }

    private void OpenAttachment(string path, string name, bool web = false)
    {
        if (!web && !File.Exists(path))
        {
            ShowNotice("找不到 " + name);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            ShowNotice("无法打开这个附件。");
        }
    }

    private void RevealAttachments(TodoFile[] files)
    {
        TodoFile? existing = files.FirstOrDefault(file => AttachmentStore.Exists(Workspace, file));
        if (existing is null || string.IsNullOrEmpty(existing.RelativePath))
        {
            ShowNotice("附件副本都不在了。");
            return;
        }
        string path = AttachmentStore.FullPath(Workspace, existing);
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ShowNotice("无法打开附件文件夹。");
        }
    }

    private void CopyAttachmentPaths(TodoFile[] files)
    {
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, files.Select(file => AttachmentStore.FullPath(Workspace, file))));
            ShowNotice("已复制 " + files.Length + " 条路径。");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            ShowNotice("复制路径失败。");
        }
    }

    private void RemoveAttachment(TodoItem item, TodoFile file)
    {
        TodoFile[] files = item.Details.Files ?? [];
        if (!files.Contains(file))
            return;
        bool hasCopy = AttachmentStore.ManagedCopy(Workspace, file) is not null;
        string message = "要从这条待办里移除「" + file.Name + "」吗？";
        if (hasCopy)
            message += "\n\n默认保留附件副本。";
        ConfirmChoice choice = ConfirmDialog.Ask(Window.GetWindow(this), "移除附件",
                message, "移除", hasCopy ? "将附件副本移到回收站" : null);
        if (!choice.Confirmed)
            return;
        if (DetailsRequested is null || DetailsRequested(item, details =>
        {
            var current = details.Files ?? [];
            int index = Array.IndexOf(current, file);
            if (index < 0)
                return details;
            var remaining = current.Where((_, slot) => slot != index).ToArray();
            return details with { Files = remaining.Length > 0 ? remaining : null };
        }) is not null)
            return;
        bool deleted = choice.DeleteFiles && DeleteAttachmentCopy(file);
        ShowNotice(deleted ? "已移除附件「" + file.Name + "」，副本已移到回收站。" : "已移除附件「" + file.Name + "」。");
    }

    private void RemoveAttachments(TodoItem item)
    {
        if (item.Details.Files is not { Length: > 0 } files)
            return;
        ConfirmChoice choice = ConfirmDialog.Ask(Window.GetWindow(this), "移除全部附件",
                "要移除这条待办的全部 " + files.Length + " 个附件吗？\n\n不勾选时，副本仍保留在 Attachments 文件夹中。",
                "全部移除", "同时删除复制过来的副本文件（移到回收站）");
        if (!choice.Confirmed)
            return;
        if (DetailsRequested is null || DetailsRequested(item, details => details with { Files = null }) is not null)
            return;
        int deleted = 0;
        if (choice.DeleteFiles)
        {
            foreach (TodoFile file in files)
            {
                if (DeleteAttachmentCopy(file))
                    deleted++;
            }
        }
        ShowNotice(deleted > 0
            ? "已移除 " + files.Length + " 个附件，其中 " + deleted + " 个副本已移到回收站。"
            : choice.DeleteFiles ? "已移除附件，副本仍在 Attachments 文件夹中。" : "已移除附件。");
    }

    // 勾选删除时把副本移到回收站；副本仍被其他任务引用或已不存在时只解除本任务的记录。
    private bool DeleteAttachmentCopy(TodoFile file)
    {
        string? path = AttachmentStore.ManagedCopy(Workspace, file);
        if (path is null || TaskFile.ReferencesAttachment(snapshot, Workspace, path))
            return false;
        return RecycleBin.Delete(path);
    }

    private void BrowseAttachments(TodoItem item)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要复制到便签的附件",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
            return;
        AddAttachmentPaths(item, dialog.FileNames);
    }

    private void RelocateAttachment(TodoItem item)
    {
        var files = item.Details.Files ?? [];
        TodoFile? missing = files.FirstOrDefault(file => !AttachmentStore.Exists(Workspace, file));
        if (missing is null)
        {
            ShowNotice("附件都在，不需要重新定位。");
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = "重新选择 " + missing.Name,
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            var replacement = AttachmentStore.Import(Workspace, dialog.FileName);
            var merged = files.Select(file => file == missing ? replacement : file).ToArray();
            DetailsRequested?.Invoke(item, details => details with { Files = merged });
            ShowNotice("已重新定位附件。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ShowNotice("无法复制所选文件。");
        }
    }

    private void EnableAttachmentDrop(TaskRow task, Border feedback)
    {
        var row = task.Face;
        row.AllowDrop = true;
        row.PreviewDragEnter += (_, args) => AttachmentDrag(args, feedback);
        row.PreviewDragOver += (_, args) => AttachmentDrag(args, feedback);
        row.PreviewDragLeave += (_, _) =>
        {
            if (attachmentHover != feedback)
                return;
            CancelAttachmentLeave();
            // A child control can leave before the next child in the same row enters.
            attachmentLeave = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                attachmentLeave = null;
                SetAttachmentHover(null);
            }));
        };
        row.PreviewDrop += (_, args) =>
        {
            SetAttachmentHover(null);
            if (!args.Data.GetDataPresent(DataFormats.FileDrop))
                return;
            args.Effects = DragDropEffects.None;
            if (CanCopyAttachment(args) && args.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                args.Effects = DragDropEffects.Copy;
                AddAttachmentPaths(task.Item, paths);
            }
            args.Handled = true;
        };
    }

    private static bool CanCopyAttachment(DragEventArgs args) =>
        (args.AllowedEffects & DragDropEffects.Copy) != 0 && args.Data.GetDataPresent(DataFormats.FileDrop);

    private void AttachmentDrag(DragEventArgs args, Border feedback)
    {
        bool canCopy = CanCopyAttachment(args);
        args.Effects = canCopy ? DragDropEffects.Copy : DragDropEffects.None;
        SetAttachmentHover(canCopy ? feedback : null);
        args.Handled = true;
    }

    private void SetAttachmentHover(Border? target)
    {
        CancelAttachmentLeave();
        if (attachmentHover == target)
            return;
        if (attachmentHover is { } previous)
            Ui.Fade(previous, previous.Opacity, 0, 110);
        attachmentHover = target;
        if (target is not null)
            Ui.Fade(target, target.Opacity, 1, Ui.FastMotion);
    }

    private void CancelAttachmentLeave()
    {
        attachmentLeave?.Abort();
        attachmentLeave = null;
    }

    // 复制可能很慢（大文件、机械硬盘、杀毒软件），放到线程池，避免拖住界面和托盘动画。
    // async void：任何未捕获异常都会终止进程，所以整段兜底捕获。
    private async void AddAttachmentPaths(TodoItem item, IEnumerable<string> paths)
    {
        try
        {
            TodoFile[] existing = item.Details.Files ?? [];
            string[] candidates = paths.Where(File.Exists).ToArray();
            string[] wanted = candidates.Take(AttachmentLimit).ToArray();
            int overflow = Math.Max(0, candidates.Length - wanted.Length);
            if (wanted.Length == 0)
            {
                ShowNotice("没有可添加的文件。");
                return;
            }
            ShowNotice(wanted.Length == 1 ? "正在添加附件…" : "正在添加 " + wanted.Length + " 个附件…");
            var (added, duplicates, tooLarge, failed) = await Task.Run(() => ImportMany(wanted, existing));
            if (added.Count == 0)
            {
                ShowNotice(tooLarge > 0 ? "文件超过 200 MB，未添加。"
                    : duplicates > 0 ? "这些附件已经在任务里了。"
                    : failed > 0 ? "附件无法读取，未添加。" : "没有可添加的文件。");
                return;
            }
            if (DetailsRequested is null)
                return;
            // 导入期间用户可能又加了附件：按当前记录合并，不能拿开始时的旧列表覆盖。
            string? error = DetailsRequested(item, details =>
            {
                var current = details.Files ?? [];
                var known = current.Select(file => file.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var fresh = added.Where(file => known.Add(file.RelativePath)).ToArray();
                return fresh.Length == 0 ? details : details with { Files = [.. current, .. fresh] };
            });
            if (error is not null)
                return;
            string message = "已添加 " + added.Count + " 个附件";
            if (tooLarge > 0)
                message += "，" + tooLarge + " 个超过 200 MB 未添加";
            if (failed > 0)
                message += "，" + failed + " 个无法读取";
            if (duplicates > 0)
                message += "，" + duplicates + " 个已经在任务里";
            if (overflow > 0)
                message += "，一次最多添加 " + AttachmentLimit + " 个";
            ShowNotice(message);
        }
        catch (Exception)
        {
            ShowNotice("添加附件失败，请检查文件是否可读。");
        }
    }

    private (List<TodoFile> Added, int Duplicates, int TooLarge, int Failed) ImportMany(string[] paths, TodoFile[] existing)
    {
        attachmentImportGate.Wait();
        try
        {
            var added = new List<TodoFile>();
            var known = existing.Select(file => file.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int duplicates = 0;
            int tooLarge = 0;
            int failed = 0;
            // 整批只读一次任务文件，去重仍以原始导入路径为准。
            var snapshot = TaskLocation.FileIn(Workspace).Read();
            foreach (string path in paths)
            {
                try
                {
                    var file = AttachmentStore.Import(Workspace, path, snapshot);
                    if (!known.Add(file.RelativePath))
                    {
                        duplicates++;
                        continue;
                    }
                    added.Add(file);
                }
                catch (AttachmentTooLargeException)
                {
                    tooLarge++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                {
                    failed++;
                }
            }
            return (added, duplicates, tooLarge, failed);
        }
        finally
        {
            attachmentImportGate.Release();
        }
    }
}

