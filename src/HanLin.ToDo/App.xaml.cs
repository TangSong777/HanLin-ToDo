using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace HanLin.ToDo;

public partial class App : Application
{
    private const int HotkeyId = 1;
    private const uint CtrlAltNoRepeat = 0x4003;
    private const uint KeyT = 0x54;
    private TaskFile tasks = null!;
    private TaskLocation taskLocation = null!;
    private bool taskDirectoryReady;
    private PreferencesFile storage = null!;
    private StartupEntry startup = null!;
    private NotePreferences preferences = new();
    private TodoSnapshot current = new("", []);
    private NoteView note = null!;
    private DesktopSurface? desktop;
    private DispatcherTimer? timer;
    private CaptureWindow? capture;
    private SettingsWindow? settingsWindow;
    private Forms.NotifyIcon? tray;
    private TrayMenu? trayMenu;
    private Drawing.Icon? trayIcon;
    private Forms.ToolStripMenuItem? visibleMenu;
    private HwndSource? hotkey;
    private EventWaitHandle? settingsSignal;
    private RegisteredWaitHandle? settingsWait;
    private Mutex? instance;
    private bool ownsInstance;
    private DisplayLayout displayLayout = null!;
    private DispatcherTimer? displayTimer;
    private DispatcherTimer? reloadTimer;
    private FileSystemWatcher? taskWatcher;
    private int taskReloadQueued;
    private int taskReloadNeedsVerification;
    private volatile bool displayChangePending;
    private bool restoringDisplayLayout;
    private bool retryDisplayPlacement;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // 运行期异常至少留下可查的记录；没有日志时只能看到窗口直接消失。
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogError("AppDomain", args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) => LogError("Dispatcher", args.Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogError("TaskScheduler", args.Exception);
            args.SetObserved();
        };
        try
        {
            string? alternate = DataDirectoryArgument(e.Args);
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(alternate ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HanLin-ToDo")));
            string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory.ToUpperInvariant())))[..16];
            string exclusiveName = @"Local\HanLinToDo-" + identity;
            bool openSettings = e.Args.Contains("--settings", StringComparer.Ordinal);
            settingsSignal = new EventWaitHandle(false, EventResetMode.AutoReset, exclusiveName + "-settings");
            instance = new Mutex(true, exclusiveName, out ownsInstance);
            if (!ownsInstance)
            {
                if (openSettings)
                    settingsSignal.Set();
                Shutdown();
                return;
            }

            _ = TextNoteEditor.PrepareEmojiAsync(Dispatcher);
            var desktopData = Path.Combine(AppContext.BaseDirectory, "Data");
            if (alternate is null && File.Exists(Path.Combine(desktopData, ".hanlin-portable")))
                directory = desktopData;

            Directory.CreateDirectory(directory);
            taskLocation = new TaskLocation(directory, commandLineOverride: alternate is not null);
            string settingsPath = Path.Combine(directory, "settings.json");
            storage = new PreferencesFile(settingsPath);
            startup = new StartupEntry(alternate is null ? "HanLin-ToDo" : "HanLin-ToDo-" + identity,
                alternate is null ? null : directory);
            preferences = storage.Read(out string? warning);
            Ui.AnimationsEnabled = preferences.AnimationsEnabled;
            displayLayout = DisplayLayout.Capture();
            warning = LoadTaskDirectory(warning);
            if (taskLocation.CanChoose && warning is null)
            {
                try
                {
                    if (preferences.StartWithWindows ?? (startup.Command is not null))
                        startup.Configure(true);
                }
                catch (Exception ex) when (IsExpected(ex))
                {
                    warning ??= "无法启用默认的登录自启，可在便签设置中开启。";
                }
            }
            Ui.SetTheme(preferences.Theme);
            textNoteStore = new TextNoteStore(Path.Combine(taskLocation.DefaultDirectory, "TextNotes"));
            note = new NoteView();
            note.Apply(preferences);
            note.SettingsRequested += () =>
            {
                if (PresentationSource.FromVisual(note) is HwndSource source)
                    ShowSettings(Forms.Screen.FromHandle(source.Handle));
                else
                    ShowSettings();
            };
            note.ColorModeRequested += ChangeColorMode;
            note.LockRequested += ToggleLock;
            note.TextNoteRequested += NewTextNote;
            note.TextNoteOpenRequested += OpenTextNote;
            note.TextNoteRenameRequested += RenameTextNote;
            note.TextNoteArchiveRequested += ArchiveTextNote;
            note.TextNoteDeleteRequested += DeleteTextNote;
            note.SaveTextNoteOrder = SaveTextNoteOrder;
            note.TopMostRequested += () => ChangePreferences(preferences with { Pinned = !preferences.Pinned });
            note.CompletedRequested += () => ChangePreferences(preferences with { ShowCompleted = !preferences.ShowCompleted });
            note.DoneChanged += (item, done) => Mutate(() => tasks.SetDone(item, done));
            note.SaveEdit = (item, draft) => Mutate(() => tasks.Edit(item, draft));
            note.AddTask = AddTask;
            note.ViewRequested += view =>
            {
                if (ChangePreferences(preferences with { TaskView = view }) && view == TodoViews.Completed)
                    note.ExpandCompletedView();
            };
            note.SortRequested += sort => ChangePreferences(preferences with { Sort = sort });
            note.DetailsRequested = (item, update) => Mutate(() => tasks.UpdateDetails(item, update));
            note.AttachmentRenameRequested = (file, name) => Mutate(() => tasks.RenameAttachment(note.Workspace, file, name));
            note.DuplicateRequested += item => Mutate(() => tasks.Duplicate(item));
            note.ReorderRequested += ReorderTasks;
            note.DeleteRequested += item => DeleteTasks([item]);
            note.RestoreRequested += RestoreTask;
            note.BatchDeleteRequested += DeleteTasks;
            note.ExportRequested += ExportTasks;
            desktop = new DesktopSurface(note, preferences, SaveWindowPlacements, displayChangePending: IsDisplayChangePending);
            note.Workspace = Path.GetDirectoryName(tasks.Path)!;
            current = CleanOldTrash();
            RefreshTasks();
            note.ShowNotice(warning);
            CreateTray();
            RegisterHotkeys();
            LoadTextNotes();
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
            {
                if (alternate is null && ReadDesktopUpdateRequest(desktopData))
                {
                    if (TryExit())
                        return;
                }
                DeliverReminders();
                note.RefreshTime();
            }, Dispatcher);
            // External edits are delivered by FileSystemWatcher. Keep a slow
            // verification pass for network/removable filesystems that may
            // omit or coalesce notifications.
            reloadTimer = new DispatcherTimer(TimeSpan.FromSeconds(60), DispatcherPriority.Background,
                (_, _) => ReloadTasks(verifyContents: true), Dispatcher);
            reloadTimer.Start();

            settingsWait = ThreadPool.RegisterWaitForSingleObject(settingsSignal,
                (_, _) => Dispatcher.BeginInvoke(new Action(ShowSettings)),
                null, Timeout.Infinite, executeOnlyOnce: false);
            if (openSettings)
                ShowSettings();
        }
        catch (Exception ex) when (IsExpected(ex) || ex is ArgumentException or InvalidOperationException)
        {
            try
            {
                ConfirmDialog.StartupError(ex.Message);
            }
            catch (Exception error) when (IsExpected(error) || error is InvalidOperationException)
            {
                // The fallback also works when the application failed to initialize its WPF resources.
                MessageBox.Show(ex.Message, "寒淋待办启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown(1);
        }
    }

    private string? LoadTaskDirectory(string? settingsWarning)
    {
        string? warning = settingsWarning;
        string directory;
        try
        {
            directory = taskLocation.Resolve(preferences.WorkingDirectory);
            taskLocation.MigrateLegacyDirectory(directory);
        }
        catch (Exception ex) when (IsExpected(ex) || ex is ArgumentException or NotSupportedException)
        {
            directory = taskLocation.DefaultDirectory;
            preferences = preferences with { WorkingDirectory = null };
            warning = "保存的工作目录无效，已使用默认目录。";
        }

        tasks = TaskLocation.FileIn(directory);
        try
        {
            current = TaskLocation.Prepare(directory, tasks, PendingLegacyFile());
            taskDirectoryReady = true;
        }
        catch (Exception ex) when (IsExpected(ex) || ex is ArgumentException or NotSupportedException)
        {
            return "无法使用工作目录。可以在便签设置中重新选择。";
        }

        if (taskLocation.CanChoose && !preferences.LegacyTasksHandled && settingsWarning is null)
        {
            try
            {
                var updated = preferences with { LegacyTasksHandled = true };
                storage.Save(updated);
                preferences = updated;
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                warning ??= "工作目录已读取。迁移状态无法保存。";
            }
        }
        ConfigureTaskWatcher();
        return warning;
    }

    private static bool ReadDesktopUpdateRequest(string data)
    {
        string request = Path.Combine(data, ".hanlin-exit");
        if (!File.Exists(Path.Combine(data, ".hanlin-portable")) || !File.Exists(request))
            return false;
        try
        {
            File.Delete(request);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string? PendingLegacyFile() => preferences.LegacyTasksHandled ? null : taskLocation.LegacyFile;

    private void RegisterHotkeys()
    {
        int taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
        hotkey = new HwndSource(new HwndSourceParameters("HanLin-ToDo Hotkey", 0, 0)
        {
            WindowStyle = Native.Popup,
            HwndSourceHook = (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message == Native.HotKeyMessage)
                {
                    switch (wParam.ToInt32())
                    {
                        case HotkeyId:
                            ShowCapture();
                            handled = true;
                            break;
                        case TextNoteHotkeyId:
                            NewTextNote();
                            handled = true;
                            break;
                    }
                }
                else if (taskbarCreated != 0 && message == taskbarCreated)
                {
                    // Reconnect a visible note when Explorer recreates the desktop and taskbar.
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => RefreshDesktop(reconnect: true)));
                }
                return IntPtr.Zero;
            }
        });
        if (!Native.RegisterHotKey(hotkey.Handle, HotkeyId, CtrlAltNoRepeat, KeyT))
            note.ShowNotice("Ctrl+Alt+T 已被占用，可以从托盘新建待办。");
        bool textNoteHotkey = Native.RegisterHotKey(hotkey.Handle, TextNoteHotkeyId, CtrlAltNoRepeat, KeyY);
        note.SetTextNoteShortcut(textNoteHotkey ? TextNoteShortcut : null);
        if (!textNoteHotkey)
            newTextNoteMenu!.ShowShortcutKeys = false;
    }

    private void CreateTray()
    {
        using var stream = GetResourceStream(new Uri("pack://application:,,,/Assets/HanLin-ToDo.ico")).Stream;
        var size = Forms.SystemInformation.SmallIconSize;
        trayIcon = new Drawing.Icon(stream, size.Width, size.Height);
        trayMenu = new TrayMenu();
        trayMenu.AddAction("新建待办", "plus", ShowCapture, "Ctrl+Alt+T");
        newTextNoteMenu = trayMenu.AddAction("新建文本便签", "file", NewTextNote, TextNoteShortcut);
        trayMenu.AddAction("重新打开所有未归档便签", "eye", RestoreTextNotes);
        visibleMenu = trayMenu.AddAction(VisibilityAction, VisibilityIcon, ToggleWindows);
        trayMenu.AddAction("设置…", "settings", ShowSettings);
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.AddAction("退出 HanLin-ToDo", "exit", () => TryExit());
        tray = new Forms.NotifyIcon { Icon = trayIcon, Text = "寒淋待办·HanLin-ToDo", ContextMenuStrip = trayMenu, Visible = true };
        tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                ToggleWindows();
        };
    }

    private void ToggleLock()
    {
        desktop?.EndDrag();
        ChangePreferences(preferences with { Locked = !preferences.Locked });
    }

    private void ShowCapture()
    {
        if (capture is null)
        {
            capture = new CaptureWindow(preferences.Theme, AddTask, Path.GetDirectoryName(tasks.Path) ?? "");
            capture.Closed += (_, _) => capture = null;
        }
        if (!capture.IsVisible)
            capture.Show();
        capture.FocusEditor();
    }

    private void RefreshTasks()
    {
        note.UpdateTasks(current);
        workspace.SetTasks(current);
    }

    private string? AddTask(TodoDraft draft) => AddTask(draft, out _);

    private string? AddTask(TodoDraft draft, out TodoItem? added)
    {
        string? error = Mutate(() => tasks.Add(draft));
        // The archive follows the active file, so the last item can be an older completed task.
        added = error is null ? current.Items.LastOrDefault(item => !item.Done) : null;
        if (added is not null &&
            !TodoViews.Includes(added, preferences.TaskView, DateTime.Now))
            ChangePreferences(preferences with { TaskView = TodoViews.All });
        return error;
    }

    private void ReorderTasks(IReadOnlyList<TodoItem> order)
    {
        var previousSort = preferences.Sort;
        if (previousSort != TaskSort.Manual && !ChangePreferences(preferences with { Sort = TaskSort.Manual }))
            return;
        string? error = Mutate(() => tasks.Reorder(order));
        if (error is not null && previousSort != TaskSort.Manual)
        {
            ChangePreferences(preferences with { Sort = previousSort });
            note.ShowNotice(error);
        }
    }

    private void DeleteTasks(IReadOnlyList<TodoItem> items)
    {
        string id = Guid.NewGuid().ToString("N");
        if (items.Count > 0 && Mutate(() => tasks.Delete(items, id)) is null)
        {
            note.EndSelection();
            note.ShowUndo(id);
        }
    }

    private void RestoreTask(string id)
    {
        if (Mutate(() => tasks.Restore(id)) is null)
        {
            note.ShowUndo(null);
            note.ShowNotice("任务已恢复。");
        }
    }

    private void ExportTasks(string heading, IReadOnlyList<TodoItem> items)
    {
        var dialog = new SaveFileDialog { DefaultExt = ".md", Filter = "Markdown 文件|*.md", FileName = "HanLin-ToDo.md" };
        try
        {
            if (dialog.ShowDialog() != true)
                return;
            tasks.ExportMarkdown(dialog.FileName, heading, items);
            note.ShowNotice($"已导出 {items.Count} 项任务。");
        }
        catch (WorkspaceAttachmentException ex)
        {
            note.ShowNotice(ex.Message);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            note.ShowNotice("无法导出任务，请检查保存位置。");
        }
    }

    private void DeliverReminders()
    {
        var now = DateTime.Now;
        if (!preferences.WindowsVisible || current.NextReminder is not { } reminder || reminder > now)
            return;
        try
        {
            var (next, titles) = tasks.ClaimReminders(now);
            if (titles.Count == 0)
                return;
            current = next;
            RefreshTasks();
            var names = string.Join("\r\n", titles.Take(3));
            if (names.Length > 190) names = names[..190] + "…";
            if (titles.Count > 3) names += $"\r\n另有 {titles.Count - 3} 条提醒";
            note.ShowNotice("到期提醒\r\n" + names);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            note.ShowNotice("提醒暂时无法保存，下次会重试。");
        }
    }

    private void ShowSettings() => ShowSettings(Forms.Screen.FromPoint(Forms.Cursor.Position));

    private void ShowSettings(Forms.Screen screen)
    {
        if (settingsWindow is null)
        {
            try
            {
                settingsWindow = new SettingsWindow(preferences, startup.Command is not null,
                    Path.GetDirectoryName(tasks.Path)!, taskLocation.CanChoose ? taskLocation.DefaultDirectory : null,
                    OpenTaskFile, OpenDataFolder, ApplySettings, CleanUnusedAttachments, screen);
                settingsWindow.LineGapChanged += PreviewLineGap;
                settingsWindow.Closed += (_, _) =>
                {
                    settingsWindow = null;
                    PreviewLineGap(null);
                };
                settingsWindow.Show();
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                ShowTrayNotice("无法读取启动设置。");
            }
        }
        else if (!settingsWindow.IsVisible)
            settingsWindow.Show();
        settingsWindow?.Activate();
    }

    private void PreviewLineGap(int? gap)
    {
        foreach (var textNote in textNotes.Values)
            textNote.EditorView.PreviewLineGap(preferences.Theme, gap);
    }

    private string? ApplySettings(NotePreferences draft, bool startWithWindows, string requestedDirectory)
    {
        var theme = draft.Theme;
        string directory;
        try
        {
            directory = taskLocation.Resolve(requestedDirectory);
        }
        catch (Exception ex) when (IsExpected(ex) || ex is ArgumentException or NotSupportedException)
        {
            return "请输入有效的工作目录完整路径。";
        }
        var replacement = TaskLocation.FileIn(directory);
        bool switching = !string.Equals(tasks.Path, replacement.Path, StringComparison.OrdinalIgnoreCase);
        if (switching && (note.IsEditingTask || capture is not null))
            return "请先保存或取消正在编辑的任务，再切换工作目录。";

        TodoSnapshot? replacementSnapshot = null;
        if (switching || !taskDirectoryReady || !Directory.Exists(directory))
        {
            string? seed = switching && (taskDirectoryReady || File.Exists(tasks.Path)) ? tasks.Path : PendingLegacyFile();
            try
            {
                replacementSnapshot = TaskLocation.Prepare(directory, replacement, seed);
            }
            catch (WorkspaceAttachmentException ex)
            {
                return ex.Message;
            }
            catch (Exception ex) when (IsExpected(ex) || ex is ArgumentException or NotSupportedException)
            {
                return "无法使用所选工作目录，请检查文件夹权限和 todo.md 的编码。";
            }
        }

        string? previous;
        try
        {
            previous = startup.Command;
            startup.Configure(startWithWindows);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return "保存开机启动设置失败。";
        }

        var updated = preferences with
        {
            Theme = theme, ShowCompleted = draft.ShowCompleted, StartWithWindows = startWithWindows,
            AnimationsEnabled = draft.AnimationsEnabled, DefaultTextNotePinned = draft.DefaultTextNotePinned
        };
        if (taskLocation.CanChoose)
            updated = updated with
            {
                WorkingDirectory = string.Equals(directory, taskLocation.DefaultDirectory, StringComparison.OrdinalIgnoreCase)
                    ? null : directory,
                LegacyTasksHandled = true
            };
        bool scaleChanged = theme.Scale != preferences.Theme.Scale && !preferences.Locked;
        bool sizeChanged = !scaleChanged && (theme.Width != preferences.Theme.Width || theme.Height != preferences.Theme.Height);
        bool saved = sizeChanged && desktop is not null
            ? desktop.RecordSizeChange(() => ChangePreferences(updated))
            : ChangePreferences(updated);
        if (saved)
        {
            if (scaleChanged)
                DesktopSurface.ResetDisplayGestures();
            if (replacementSnapshot is not null)
            {
                tasks = replacement;
                current = replacementSnapshot;
                taskDirectoryReady = true;
                if (switching)
                {
                    note.ShowUndo(null);
                    note.EndSelection();
                }
                note.Workspace = Path.GetDirectoryName(tasks.Path)!;
                ConfigureTaskWatcher();
                RefreshTasks();
            }
            return null;
        }
        try
        {
            startup.SetCommand(previous);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return "便签设置保存失败。开机启动设置已更新。";
        }
        return "保存便签设置失败。";
    }

    private void ChangeColorMode(NoteColorMode mode)
    {
        if (mode == preferences.Theme.ColorMode)
            return;
        ChangePreferences(preferences with { Theme = preferences.Theme with { ColorMode = mode } });
    }

    private bool ChangePreferences(NotePreferences next, bool keepLockedGeometry = true)
    {
        if (keepLockedGeometry)
            next = preferences.PreserveLockedGeometry(next);
        var positions = CaptureDisplayPositions();
        foreach (var (id, textNote) in textNotes)
            if (textNote.PlacementWithTheme(next.Theme) is { } placement)
                positions[id] = placement;
        if (next.Left is not null && next.Top is not null)
            positions[Guid.Empty] = NotePlacement.From(next);
        next = StoreDisplayPositions(next, displayLayout, positions);
        try
        {
            storage.Save(next);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            note.ShowNotice("保存便签设置失败。");
            return false;
        }
        ApplyPreferences(next);
        return true;
    }

    private void ApplyPreferences(NotePreferences next)
    {
        // The main window's dimensions are not part of the text notes' shared appearance.
        var previousTheme = preferences.Theme with { Width = next.Theme.Width, Height = next.Theme.Height };
        bool themeChanged = next.Theme != previousTheme;
        if (next.Theme.Accent != preferences.Theme.Accent || next.Theme.Surface != preferences.Theme.Surface
            || next.Theme.Font != preferences.Theme.Font || next.Theme.TitleFont != preferences.Theme.TitleFont
            || next.Theme.ColorMode != preferences.Theme.ColorMode)
            Ui.SetTheme(next.Theme);
        preferences = next;
        Ui.AnimationsEnabled = next.AnimationsEnabled;
        note.Apply(preferences);
        desktop?.Apply(preferences);
        if (themeChanged)
            foreach (var textNote in textNotes.Values)
                textNote.UpdateTheme(next.Theme);
        settingsWindow?.FollowWindowGeometry(preferences);
        note.ShowNotice(null);
    }

    private static void LogError(string source, Exception? error)
    {
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HanLin-ToDo", "logs");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "error.log");
            if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024)
                File.Move(path, path + ".1", overwrite: true);
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 记日志失败不能反过来影响程序。
        }
    }

    private const int TrashRetentionDays = 365;

    // 回收站只保留最近一年，启动时顺手清掉过期条目。
    private TodoSnapshot CleanOldTrash()
    {
        DateTime cutoff = DateTime.Now.AddDays(-TrashRetentionDays);
        // 刚读入的快照里没有过期条目时不再重读整份任务文件。
        if (!current.Catalog.Deleted.Any(entry => entry.DeletedAt is { } at && at < cutoff))
            return current;
        try
        {
            return tasks.CleanTrash(cutoff);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return current;
        }
    }

    private async Task<(int Removed, long Bytes, string? Error)> CleanUnusedAttachments()
    {
        try
        {
            string directory = Path.GetDirectoryName(tasks.Path)!;
            // 逐个移入回收站可能较慢，放到线程池，设置窗口不会僵住。
            return await Task.Run(() =>
            {
                // 以磁盘上的最新任务为准，避免设置窗口打开期间的改动被误判为孤儿。
                var snapshot = tasks.Read();
                int removed = 0;
                long bytes = 0;
                foreach (string path in AttachmentStore.Orphans(directory, snapshot))
                {
                    try
                    {
                        long size = new FileInfo(path).Length;
                        // 孤儿附件也走系统回收站，误清理后还能还原。
                        if (!RecycleBin.Delete(path))
                            File.Delete(path);
                        removed++;
                        bytes += size;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
                return (removed, bytes, (string?)null);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0, "清理失败：" + ex.Message);
        }
    }

    private string? Mutate(Func<TodoSnapshot> change)
    {
        try
        {
            current = change();
            RefreshTasks();
            note.ShowNotice(null);
            return null;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            ReloadTasks();
            RefreshTasks();
            string message = ex is IOException &&
                (ex.Message.StartsWith("任务", StringComparison.Ordinal) || ex.Message.StartsWith("附件", StringComparison.Ordinal))
                ? ex.Message : "保存任务失败，请检查 todo.md 是否可写。";
            note.ShowNotice(message);
            return message;
        }
    }

    private void ReloadTasks() => ReloadTasks(verifyContents: false);

    private void ReloadTasks(bool verifyContents)
    {
        const string readError = "无法读取 todo.md，请检查工作目录、文件权限及编码。";
        try
        {
            if (tasks.Reload(current, verifyContents) is not { } next)
                return;
            if (!ReferenceEquals(next, current))
            {
                current = next;
                RefreshTasks();
            }
            note.ClearNotice(readError);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            note.ShowNotice(readError);
        }
    }

    private void ConfigureTaskWatcher()
    {
        taskWatcher?.Dispose();
        taskWatcher = null;
        string? directory = Path.GetDirectoryName(tasks.Path);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;
        try
        {
            var watcher = new FileSystemWatcher(directory)
            {
                Filter = "*",
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite |
                    NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.Attributes
            };
            watcher.Changed += OnTaskFileChanged;
            watcher.Created += OnTaskFileChanged;
            watcher.Deleted += OnTaskFileChanged;
            watcher.Renamed += OnTaskFileRenamed;
            watcher.Error += OnTaskWatcherError;
            watcher.EnableRaisingEvents = true;
            taskWatcher = watcher;
        }
        catch (Exception ex) when (IsExpected(ex) || ex is ArgumentException or InvalidOperationException)
        {
            // The 60-second verification timer remains available when a
            // provider cannot create a watcher for the selected directory.
            LogError("TaskWatcher", ex);
        }
    }

    private void OnTaskFileChanged(object sender, FileSystemEventArgs args)
    {
        if (IsTaskFilePath(args.FullPath))
            QueueTaskReload(verifyContents: false);
    }

    private void OnTaskFileRenamed(object sender, RenamedEventArgs args)
    {
        if (IsTaskFilePath(args.OldFullPath) || IsTaskFilePath(args.FullPath))
            QueueTaskReload(verifyContents: false);
    }

    private void OnTaskWatcherError(object sender, ErrorEventArgs args) => QueueTaskReload(verifyContents: true);

    private bool IsTaskFilePath(string path)
    {
        string name = Path.GetFileName(path);
        return name.Equals(Path.GetFileName(tasks.Path), StringComparison.OrdinalIgnoreCase)
            || name.Equals("已完成.md", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".待办归档事务.json", StringComparison.OrdinalIgnoreCase);
    }

    private void QueueTaskReload(bool verifyContents)
    {
        if (verifyContents)
            Interlocked.Exchange(ref taskReloadNeedsVerification, 1);
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref taskReloadQueued, 1) != 0)
            return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Interlocked.Exchange(ref taskReloadQueued, 0);
                bool verify = Interlocked.Exchange(ref taskReloadNeedsVerification, 0) != 0;
                ReloadTasks(verify);
            }));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref taskReloadQueued, 0);
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            var directory = Path.GetDirectoryName(tasks.Path)!;
            Directory.CreateDirectory(directory);
            using var folder = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            note.ShowNotice("无法打开数据文件夹。");
        }
    }

    private void OpenTaskFile()
    {
        try
        {
            tasks.EnsureExists();
            Process.Start(new ProcessStartInfo(tasks.Path) { UseShellExecute = true });
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            note.ShowNotice("无法打开 todo.md，请检查 Markdown 文件的默认打开方式。");
        }
    }

    private string VisibilityAction => preferences.WindowsVisible ? "隐藏所有窗口" : "显示所有窗口";
    private string VisibilityIcon => preferences.WindowsVisible ? "eye-off" : "eye";

    private void ShowTrayNotice(string message)
    {
        if (preferences.WindowsVisible)
            note.ShowNotice(message);
        else
            tray?.ShowBalloonTip(3000, "寒淋待办", message, Forms.ToolTipIcon.Info);
    }

    private void ToggleWindows()
    {
        bool visible = !preferences.WindowsVisible;
        preferences = preferences with { WindowsVisible = visible };
        try
        {
            storage.Save(preferences);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogError("WindowVisibility", ex);
            ShowTrayNotice("窗口已切换，但暂时无法保存显示状态。");
        }

        // Keep draft editors alive. Modal dialogs must retain their own lifetime.
        foreach (var window in Windows.OfType<TrayWindow>().ToArray())
        {
            if (visible)
                window.Show();
            else
                window.Hide();
        }
        if (visibleMenu is not null)
        {
            visibleMenu.Tag = VisibilityIcon;
            visibleMenu.Text = VisibilityAction;
        }
        RefreshDesktop();
    }

    private void RefreshDesktop(bool reconnect = false)
    {
        try
        {
            desktop?.SetVisible(preferences.WindowsVisible);
            // Explorer can restart while a single note is open over a hidden group.
            foreach (var textNote in textNotes.Values)
                textNote.RefreshDesktop(reconnect ? textNote.Surface.VisibilityRequested : preferences.WindowsVisible);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ExternalException)
        {
            Debug.WriteLine(ex);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        timer?.Stop();
        reloadTimer?.Stop();
        taskWatcher?.Dispose();
        displayTimer?.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        settingsWait?.Unregister(null);
        if (hotkey is { IsDisposed: false })
        {
            Native.UnregisterHotKey(hotkey.Handle, HotkeyId);
            Native.UnregisterHotKey(hotkey.Handle, TextNoteHotkeyId);
            hotkey.Dispose();
        }
        if (tray is not null)
        {
            tray.Visible = false;
            tray.Dispose();
        }
        trayMenu?.Dispose();
        trayIcon?.Dispose();
        foreach (var textNote in textNotes.Values)
        {
            textNote.PrepareForExit(recoverFocus: false);
            textNote.Release();
        }
        desktop?.Dispose();
        if (ownsInstance)
            instance?.ReleaseMutex();
        instance?.Dispose();
        settingsSignal?.Dispose();
        base.OnExit(e);
    }

    private static string? DataDirectoryArgument(string[] args)
    {
        int index = Array.IndexOf(args, "--data-dir");
        if (index < 0)
            return null;
        if (index == args.Length - 1 || string.IsNullOrWhiteSpace(args[index + 1]))
            throw new ArgumentException("--data-dir 需要一个文件夹路径。");
        return args[index + 1];
    }

    private static bool IsExpected(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or Win32Exception or SecurityException or DecoderFallbackException;
}

internal sealed class StartupEntry(string name, string? customData)
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? Command
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(name) as string;
        }
    }

    public void Configure(bool enabled)
    {
        string? command = enabled ? $"\"{Environment.ProcessPath}\" --startup" : null;
        if (command is not null && customData is not null)
            command += $" --data-dir \"{customData}\"";
        if (command != Command)
            SetCommand(command);
    }

    public void SetCommand(string? command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (command is null)
            key.DeleteValue(name, throwOnMissingValue: false);
        else
            key.SetValue(name, command, RegistryValueKind.String);
    }
}
