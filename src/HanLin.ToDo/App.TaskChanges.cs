using System;
using System.IO;
using System.Threading;
using System.Windows.Threading;

namespace HanLin.ToDo;

public partial class App
{
    [Flags]
    private enum TaskChange { Active = 1, Archive = 2, Reconnect = 4 }

    private DispatcherTimer? reloadTimer;
    private FileSystemWatcher? taskWatcher;
    private FileSystemWatcher? archiveWatcher;
    private int pendingTaskChanges;

    private void ConfigureTaskWatcher()
    {
        taskWatcher?.Dispose();
        archiveWatcher?.Dispose();
        taskWatcher = Watch(Path.GetDirectoryName(tasks.Path)!, Path.GetFileName(tasks.Path),
            AttachmentStore.ArchiveFolderName);
        archiveWatcher = Watch(tasks.ArchiveDirectory, TaskFile.ArchiveFileName, TaskFile.JournalFileName);
    }

    private FileSystemWatcher? Watch(string directory, string file, string secondEntry)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            if (!Directory.Exists(directory)) return null;
            if (directory == tasks.ArchiveDirectory)
                AttachmentStore.CheckArchiveEntry(directory, FileAttributes.Directory);

            // Only watch the two directories containing tasks. Workspaces can
            // also contain large, frequently changing attachment trees.
            watcher = new FileSystemWatcher(directory)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                    NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Filters.Add(file);
            watcher.Filters.Add(secondEntry);
            watcher.Changed += TaskFileChanged;
            watcher.Created += TaskFileChanged;
            watcher.Deleted += TaskFileChanged;
            watcher.Renamed += TaskFileChanged;
            watcher.Error += (_, _) => QueueTaskReload(TaskChange.Reconnect);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (IsExpected(ex) || ex is ArgumentException or InvalidOperationException)
        {
            watcher?.Dispose();
            LogError("TaskWatcher", ex);
            return null;
        }
    }

    private void TaskFileChanged(object sender, FileSystemEventArgs args)
    {
        if (sender == archiveWatcher)
        {
            QueueTaskReload(TaskChange.Archive);
            return;
        }
        if (sender != taskWatcher) return;
        const string folder = AttachmentStore.ArchiveFolderName;
        if (string.Equals(args.Name, folder, StringComparison.OrdinalIgnoreCase) ||
            args is RenamedEventArgs rename && string.Equals(rename.OldName, folder, StringComparison.OrdinalIgnoreCase))
        {
            if (args.ChangeType != WatcherChangeTypes.Changed)
                QueueTaskReload(TaskChange.Reconnect);
            return;
        }
        QueueTaskReload(TaskChange.Active);
    }

    private void QueueTaskReload(TaskChange change)
    {
        if (Dispatcher.HasShutdownStarted || Interlocked.Or(ref pendingTaskChanges, (int)change) != 0)
            return;

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyTaskChanges));
        }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted)
        {
            Interlocked.Exchange(ref pendingTaskChanges, 0);
        }
    }

    private void ApplyTaskChanges()
    {
        var changes = (TaskChange)Interlocked.Exchange(ref pendingTaskChanges, 0);
        if (Dispatcher.HasShutdownStarted) return;
        if ((changes & TaskChange.Reconnect) != 0)
            ConfigureTaskWatcher();
        ReloadTasks(verifyArchive: changes != TaskChange.Active);
    }

    // Providers can drop notifications while a drive is disconnected.
    private void VerifyTaskDirectory()
    {
        if (taskWatcher is null || (archiveWatcher is not null) != Directory.Exists(tasks.ArchiveDirectory))
            ConfigureTaskWatcher();
        ReloadTasks();
    }
}
