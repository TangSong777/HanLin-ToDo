using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal sealed partial class NoteView
{
    private bool searchQueued;
    private double? scrollBeforeSearch;
    private TextBox quickInput = null!;
    private DatePicker quickDate = null!;
    private System.Windows.Controls.Calendar? quickKeyboardCalendar;
    private DateTime? quickDateAtOpen;
    private DateTime? quickDateBeforeKeyboardSelection;
    private DeadlineTimeBox quickTime = null!;
    private Grid quickDeadlineRow = null!;
    private TextBlock quickDeadlineLabel = null!;
    private TextBox searchInput = null!;
    private DockPanel searchRow = null!;
    private readonly Border undoToast;
    private Button viewButton = null!;
    private TextBlock viewLabel = null!;
    private readonly DispatcherTimer undoTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private string? undoId;
    public long DeleteUndoTime { get; private set; }
    private bool selecting;
    private readonly HashSet<TodoItem> selected = [];

    public Func<TodoDraft, string?>? AddTask { get; set; }
    public event Action<string>? ViewRequested;
    public event Action<TaskSort>? SortRequested;
    public Func<TodoItem, Func<TodoDetails, TodoDetails>, string?>? DetailsRequested { get; set; }
    public event Action<TodoItem>? DuplicateRequested;
    public event Action<IReadOnlyList<TodoItem>>? ReorderRequested;
    public event Action<TodoItem>? DeleteRequested;
    public event Action<string>? RestoreRequested;
    public event Action<IReadOnlyList<TodoItem>>? BatchDeleteRequested;
    public event Action<string, IReadOnlyList<TodoItem>>? ExportRequested;

    private static readonly string[] FilterViews =
    [
        TodoViews.All, TodoViews.Planned, TodoViews.Overdue, TodoViews.Completed
    ];

    private static readonly (TaskSort Mode, string Label)[] SortChoices =
    [
        (TaskSort.Due, "截止日期"), (TaskSort.Title, "任务名称"),
        (TaskSort.Newest, "最新创建"), (TaskSort.Manual, "手动顺序")
    ];

    private string ActiveView => settings.TaskView;
    private string SearchQuery => searchInput.Text.Trim();

    private StackPanel CreateTaskInput()
    {
        var panel = new StackPanel { Margin = new Thickness(12, 6, 12, 2) };
        quickInput = Ui.Input("添加待办");
        quickInput.MinHeight = 32;
        quickInput.MaxLength = 300;
        var quickRow = new DockPanel();
        quickDate = new DatePicker
        {
            Style = (Style)Application.Current.FindResource("QuickDatePicker"),
            Language = XmlLanguage.GetLanguage("zh-CN"),
            FirstDayOfWeek = DayOfWeek.Monday,
            Tag = "快速选择截止日期",
            Width = 30, Height = 30,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };
        quickDate.AutomationName("快速添加截止日期");
        DockPanel.SetDock(quickDate, Dock.Right);
        quickRow.Children.Add(quickDate);
        quickRow.Children.Add(Watermark(quickInput, "输入待办，回车添加"));
        panel.Children.Add(quickRow);
        panel.Children.Add(CreateQuickDeadlineRow());
        quickInput.KeyDown += ConfirmQuickTask;
        quickInput.PreviewKeyDown += OpenQuickCalendar;
        quickTime.PreviewKeyDown += ConfirmQuickTask;
        quickDate.CalendarOpened += (_, _) => quickDateAtOpen = quickDate.SelectedDate;
        quickDate.SelectedDateChanged += (_, _) =>
        {
            if (!quickDate.IsDropDownOpen)
                UpdateQuickDeadline();
        };
        quickDate.CalendarClosed += (_, _) =>
        {
            if (quickKeyboardCalendar is { } keyboard)
            {
                keyboard.PreviewKeyDown -= OnQuickCalendarKey;
                quickKeyboardCalendar = null;
            }
            var priorDate = quickDateAtOpen;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (quickDate.IsDropDownOpen)
                    return;
                UpdateQuickDeadline();
                var focus = Keyboard.FocusedElement;
                bool focusReleased = focus is null || focus is Visual visual && PresentationSource.FromVisual(visual) is null;
                if (quickDate.IsKeyboardFocusWithin || quickDate.SelectedDate != priorDate && focusReleased)
                    quickInput.Focus();
                RefreshDeferredRows();
            }));
        };
        quickTime.DropDownClosed += (_, _) => RefreshDeferredRows();

        panel.Children.Add(CreateTaskSearch());
        PreviewKeyDown += TaskShortcuts;
        KeyDown += DismissSearchOrSelection;
        return panel;
    }

    private DockPanel CreateTaskSearch()
    {
        searchInput = Ui.Input("搜索待办");
        searchInput.MaxLength = 300;
        searchRow = new DockPanel { Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
        var clearSearch = Ui.Button("清空", () =>
        {
            searchInput.Clear();
            searchInput.Focus();
        });
        clearSearch.AutomationName("清空搜索词");
        clearSearch.Visibility = Visibility.Collapsed;
        clearSearch.Margin = new Thickness(4, 0, 0, 0);
        clearSearch.Padding = new Thickness(6, 0, 6, 0);
        void UpdateClearButton() => clearSearch.Visibility =
            searchInput.Text.Length > 0 && searchRow.ActualWidth >= 150 ? Visibility.Visible : Visibility.Collapsed;
        searchRow.SizeChanged += (_, _) => UpdateClearButton();
        searchInput.TextChanged += (_, _) =>
        {
            UpdateClearButton();
            searchPendingExpanded = searchCompletedExpanded = true;
            if (searchQueued) return;
            searchQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplySearch));
        };
        var closeSearch = Ui.Button("关闭搜索", CloseSearch, "close");
        closeSearch.Margin = new Thickness(2, 0, 0, 0);
        closeSearch.Width = 26;
        DockPanel.SetDock(closeSearch, Dock.Right);
        searchRow.Children.Add(closeSearch);
        DockPanel.SetDock(clearSearch, Dock.Right);
        searchRow.Children.Add(clearSearch);
        searchRow.Children.Add(Watermark(searchInput, "搜索全部任务"));
        searchInput.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None || args.Key is not (Key.Enter or Key.Down or Key.Up))
                return;
            args.Handled = true;
            ApplySearch();
            if (rowOrder.Count > 0)
                taskRows[args.Key == Key.Up ? rowOrder[^1] : rowOrder[0]].Check.Focus();
        };

        return searchRow;
    }

    private void DismissSearchOrSelection(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None || IsPickerOpen)
            return;
        if (searchRow.Visibility == Visibility.Visible)
            CloseSearch();
        else if (selecting)
            EndSelection();
        else
            return;
        args.Handled = true;
    }

    private Grid CreateQuickDeadlineRow()
    {
        quickDeadlineRow = new Grid { Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        quickDeadlineRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        quickDeadlineRow.ColumnDefinitions.Add(new() { Width = new GridLength(75) });
        quickDeadlineRow.ColumnDefinitions.Add(new() { Width = new GridLength(30) });
        quickDeadlineLabel = Label("", 12, "MutedBrush");
        quickDeadlineLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        quickDeadlineLabel.VerticalAlignment = VerticalAlignment.Center;
        quickDeadlineLabel.Margin = new Thickness(8, 0, 4, 0);
        quickDeadlineRow.Children.Add(quickDeadlineLabel);
        quickTime = new DeadlineTimeBox();
        quickTime.SetResourceReference(Control.FontSizeProperty, "NoteSize12");
        quickTime.AutomationName("快速截止时间");
        Grid.SetColumn(quickTime, 1);
        quickDeadlineRow.Children.Add(quickTime);
        var clearDate = Ui.Button("清除快速截止日期", () =>
        {
            ClearQuickDeadline();
            ShowNotice(null);
            quickInput.Focus();
        }, "close");
        Grid.SetColumn(clearDate, 2);
        quickDeadlineRow.Children.Add(clearDate);
        return quickDeadlineRow;
    }

    private void UpdateQuickDeadline()
    {
        if (quickDate.SelectedDate is not { } day)
        {
            quickDeadlineRow.Visibility = Visibility.Collapsed;
            quickDate.Background = Brushes.Transparent;
            return;
        }
        quickDeadlineLabel.Text = "截止 · " + day.ToString(day.Year == DateTime.Today.Year ? "M月d日" : "yyyy/M/d",
            CultureInfo.InvariantCulture);
        quickDate.SetResourceReference(Control.BackgroundProperty, "TintBrush");
        quickDeadlineRow.Visibility = Visibility.Visible;
    }

    private void ClearQuickDeadline()
    {
        quickDate.SelectedDate = null;
        quickDate.DisplayDate = DateTime.Today;
        quickTime.Reset();
    }

    private void ConfirmQuickTask(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || quickDate.IsDropDownOpen || quickTime.IsDropDownOpen)
            return;
        SubmitQuickTask();
        args.Handled = true;
    }

    // 在快速录入框按 Tab 直接展开日历，方向键选日期，Enter 确认后回到输入框。
    private void OpenQuickCalendar(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Tab || args.KeyboardDevice.Modifiers != ModifierKeys.None || IsPickerOpen)
            return;
        quickDate.ApplyTemplate();
        if (quickDate.Template.FindName("PART_Popup", quickDate) is not Popup { Child: System.Windows.Controls.Calendar calendar })
            return;
        quickDateBeforeKeyboardSelection = quickDate.SelectedDate;
        DateTime start = quickDateBeforeKeyboardSelection ?? DateTime.Today;
        quickDate.SelectedDate = start;
        quickDate.DisplayDate = start;
        quickDateAtOpen = start;
        quickKeyboardCalendar = calendar;
        calendar.PreviewKeyDown += OnQuickCalendarKey;
        args.Handled = true;
        quickDate.IsDropDownOpen = true;
    }

    private void OnQuickCalendarKey(object sender, KeyEventArgs args)
    {
        if (!quickDate.IsDropDownOpen || args.KeyboardDevice.Modifiers != ModifierKeys.None)
            return;
        if (args.Key == Key.Escape)
        {
            quickDate.SelectedDate = quickDateBeforeKeyboardSelection;
            quickDateAtOpen = quickDateBeforeKeyboardSelection;
            return;
        }
        if (args.Key != Key.Enter || quickKeyboardCalendar?.DisplayMode != CalendarMode.Month)
            return;
        args.Handled = true;
        quickDate.IsDropDownOpen = false;
        quickDateBeforeKeyboardSelection = null;
        UpdateQuickDeadline();
        // 第一次 Enter 只确认日期，再按一次 Enter 才保存任务。
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => quickInput.Focus()));
    }

    private StackPanel CreateTaskNavigation()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        viewButton = Ui.Button("筛选待办", ShowViews);
        viewButton.Padding = new Thickness(4, 1, 4, 1);
        viewButton.MinHeight = 25;
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        viewLabel = Label("全部", 12, "MutedBrush");
        viewLabel.VerticalAlignment = VerticalAlignment.Center;
        viewLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        viewLabel.MaxWidth = 92;
        content.Children.Add(viewLabel);
        var chevron = Ui.Glyph("chevron");
        chevron.Width = 10;
        chevron.Height = 10;
        chevron.Margin = new Thickness(3, 0, 1, 0);
        chevron.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(chevron);
        viewButton.Content = content;
        bar.Children.Add(viewButton);
        var search = Ui.Button("搜索待办", ShowSearch, "search");
        search.Height = 26;
        search.Width = 26;
        search.MinHeight = 26;
        search.Margin = new Thickness(0, 0, 5, 0);
        bar.Children.Add(search);
        return bar;
    }

    private void RefreshTaskNavigation()
    {
        string label = selecting ? $"已选 {selected.Count} 项"
            : SearchQuery.Length > 0 ? "搜索结果" : TodoViews.Label(ActiveView);
        viewLabel.Text = viewLabel.MaxWidth >= 56 ? label
            : selecting ? $"{selected.Count} 项"
            : SearchQuery.Length > 0 ? "结果" : label;
        viewButton.ToolTip = selecting ? "批量操作" : "筛选待办 · " + label;
        viewButton.AutomationName((selecting ? "批量操作 " : "筛选待办 ") + label);
        if (undoId is not null && !snapshot.Catalog.Deleted.Any(task => task.Id == undoId || task.BatchId == undoId))
            ShowUndo(null);
    }

    private void SubmitQuickTask()
    {
        string title = quickInput.Text.Trim();
        if (title.Length == 0)
            return;
        if (title.IndexOfAny(['\r', '\n']) >= 0)
        {
            ShowNotice("请在输入栏输入一行任务名称。");
            return;
        }
        TodoDeadline? due = null;
        if (quickDate.SelectedDate is { } day)
        {
            if (!quickTime.TryRead(out var time))
            {
                ShowNotice(DeadlineTimeBox.InvalidTime);
                quickTime.FocusInput();
                return;
            }
            due = new TodoDeadline(DateOnly.FromDateTime(day), time);
        }
        if (AddTask?.Invoke(new TodoDraft(title, due, new())) is not null)
            return;
        if (!pendingExpanded)
        {
            pendingExpanded = true;
            Render();
        }
        quickInput.Clear();
        ClearQuickDeadline();
        if (SearchQuery.Length > 0)
            CloseSearch();
        quickInput.Focus();
    }

    private void ShowSearch()
    {
        searchRow.Visibility = Visibility.Visible;
        searchInput.Focus();
        searchInput.SelectAll();
    }

    private void ApplySearch()
    {
        if (!searchQueued) return;
        searchQueued = false;
        bool filtering = SearchQuery.Length > 0;
        if (filtering)
            scrollBeforeSearch ??= taskScroll.VerticalOffset;
        Render(reuseRows: true, searchChanged: true);
        if (filtering)
            taskScroll.ScrollToTop();
        else if (scrollBeforeSearch is { } offset)
        {
            taskScroll.ScrollToVerticalOffset(offset);
            scrollBeforeSearch = null;
        }
    }

    private void CloseSearch()
    {
        searchRow.Visibility = Visibility.Collapsed;
        searchInput.Clear();
        quickInput.Focus();
    }

    private void TaskShortcuts(object sender, KeyEventArgs args)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || IsPickerOpen)
            return;
        if (args.Key == Key.F)
            ShowSearch();
        else if (args.Key == Key.N)
            quickInput.Focus();
        else if (args.Key == Key.A && selecting && Keyboard.FocusedElement is not TextBoxBase)
            SelectVisibleTasks();
        else if (args.Key == Key.OemComma)
            SettingsRequested?.Invoke();
        else
            return;
        args.Handled = true;
    }

    private void ShowViews()
    {
        var menu = CreateMenu();
        menu.PlacementTarget = viewButton;
        menu.Placement = PlacementMode.Top;
        if (selecting)
        {
            FillBatchMenu(menu);
            menu.IsOpen = true;
            return;
        }
        void AddView(string key) => menu.Items.Add(Menu(TodoViews.Label(key), () =>
        {
            if (SearchQuery.Length > 0) CloseSearch();
            ViewRequested?.Invoke(key);
        }, ActiveView == key));
        foreach (string view in FilterViews)
            AddView(view);
        menu.Items.Add(MenuDivider());
        var sorting = MenuBranch("排序", "dots");
        foreach (var (kind, label) in SortChoices)
            sorting.Items.Add(Menu(label, () => SortRequested?.Invoke(kind), settings.Sort == kind));
        menu.Items.Add(sorting);
        if (ActiveView != TodoViews.Trash || SearchQuery.Length > 0)
        {
            menu.Items.Add(Menu("批量选择", () => { selecting = true; Render(); }));
            menu.Items.Add(Menu("导出当前视图", () => ExportRequested?.Invoke(
                SearchQuery.Length > 0 ? "搜索结果" : TodoViews.Label(ActiveView), VisibleTasks())));
        }
        menu.Items.Add(MenuDivider());
        AddView(TodoViews.Trash);
        menu.IsOpen = true;
    }

    private void PopulateItemMenu(ContextMenu menu, TodoItem item)
    {
        menu.Items.Clear();
        menu.Items.Add(Menu("编辑待办", () => BeginEdit(item), icon: "pencil", gesture: "F2"));
        if (Guid.TryParse(item.Details.Id, out var id))
        {
            menu.Items.Add(Menu("复制待办引用", () => CopyReference(new NoteTarget(id, Task: true), item.Title)));
            AddBacklinks(menu, id, true);
        }
        menu.Items.Add(Menu("复制任务", () => DuplicateRequested?.Invoke(item), icon: "copy", gesture: "Ctrl+D"));
        menu.Items.Add(MenuDivider());
        AddAttachmentMenuItems(menu, item);
        menu.Items.Add(MenuDivider());
        var remove = Menu("移到回收站", () => DeleteRequested?.Invoke(item), icon: "trash", gesture: "Delete");
        remove.SetResourceReference(Control.ForegroundProperty, "OverdueBrush");
        menu.Items.Add(remove);
    }

    private void HandleTaskRowShortcut(TodoItem item, KeyEventArgs args, ContextMenu? menu = null)
    {
        if (selecting || !taskRows.TryGetValue(item, out var row))
            return;
        Action? action = (args.Key, args.KeyboardDevice.Modifiers) switch
        {
            (Key.Delete, ModifierKeys.None) => () => DeleteRequested?.Invoke(item),
            (Key.F2, ModifierKeys.None) => () => BeginEdit(item),
            (Key.D, ModifierKeys.Control) => () => DuplicateRequested?.Invoke(item),
            _ => null
        };
        if (action is not null)
            RunRowShortcut(args, row.Check, action, menu);
    }

    private static void RunRowShortcut(KeyEventArgs args, Control rowControl, Action action, ContextMenu? menu)
    {
        args.Handled = true;
        if (args.IsRepeat || !rowControl.IsLoaded || !rowControl.IsVisible)
            return;
        if (menu is not null)
        {
            menu.IsOpen = false;
            rowControl.Focus();
        }
        action();
    }

    private Border CreateUndoToast()
    {
        var message = Label("已移入回收站", 11, "InkBrush");
        message.VerticalAlignment = VerticalAlignment.Center;
        var undo = Ui.Button("撤销", UndoDelete);
        undo.AutomationName("撤销删除");
        undo.SetResourceReference(Control.FontSizeProperty, "NoteSize11");
        undo.FontWeight = FontWeights.SemiBold;
        undo.MinHeight = 22;
        undo.Margin = new Thickness(4, 0, 0, 0);
        undo.Padding = new Thickness(6, 1, 6, 1);
        undo.Cursor = Cursors.Hand;
        undo.SetResourceReference(Control.ForegroundProperty, "OverdueBrush");

        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(message);
        content.Children.Add(undo);
        var toast = new Border
        {
            Child = content,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 1, 3, 1),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed
        };
        toast.SetResourceReference(BackgroundProperty, "TintBrush");
        toast.SetResourceReference(BorderBrushProperty, "AccentBrush");
        return toast;
    }

    public void ShowUndo(string? id)
    {
        undoTimer.Stop();
        undoId = id;
        DeleteUndoTime = id is null ? 0 : Stopwatch.GetTimestamp();
        if (id is null)
        {
            if (undoToast.Visibility == Visibility.Visible)
                Ui.SlideFadeOut(undoToast, 8, 130, () =>
                {
                    if (undoId is null)
                        undoToast.Visibility = Visibility.Collapsed;
                });
            return;
        }
        bool appearing = undoToast.Visibility != Visibility.Visible;
        undoToast.Visibility = Visibility.Visible;
        if (appearing)
            Ui.SlideFadeIn(undoToast, 10, 170);
        undoTimer.Start();
    }

    public void UndoDelete()
    {
        if (undoId is { } id) RestoreRequested?.Invoke(id);
    }

    private void RenderTrash()
    {
        var trash = snapshot.Catalog.Deleted;
        taskCount.Text = $"{trash.Length} 项";
        // 条目按删除时间从新到旧排列，只铺最近的一批，避免一年积累的回收站拖慢渲染。
        var recent = trash.Length <= TrashRowLimit ? trash : trash[..TrashRowLimit];
        foreach (var item in recent)
        {
            var row = new DockPanel { Margin = new Thickness(4, 3, 2, 1) };
            var restore = Ui.Button("恢复", () => RestoreRequested?.Invoke(item.Id));
            restore.AutomationName("恢复 " + item.Title);
            DockPanel.SetDock(restore, Dock.Right);
            row.Children.Add(restore);
            var title = Ui.Text(item.Title, TypeSizes.Body, "MutedBrush");
            title.VerticalAlignment = VerticalAlignment.Center;
            title.TextWrapping = TextWrapping.Wrap;
            row.Children.Add(title);
            pending.Children.Add(row);
        }
        if (trash.Length == 0)
        {
            var empty = Label("回收站是空的", 14, "MutedBrush");
            empty.Margin = new Thickness(6, 12, 6, 10);
            pending.Children.Add(empty);
        }
        else if (recent.Length < trash.Length)
        {
            var hint = Label("仅显示最近 " + TrashRowLimit + " 条，共 " + trash.Length + " 条。", 11, "MutedBrush");
            hint.Margin = new Thickness(6, 2, 6, 6);
            pending.Children.Add(hint);
        }
    }

    private TodoItem[] VisibleTasks()
    {
        string query = SearchQuery;
        string view = ActiveView;
        return TodoViews.Sort(snapshot.Items.Where(item => query.Length > 0 ? TodoViews.Matches(item, query)
            : TodoViews.Includes(item, view, lastRender)), settings.Sort).ToArray();
    }

    private void SetRowSelectionOrDone(TaskRow source, bool enabled)
    {
        var item = source.Item;
        if (!taskRows.TryGetValue(item, out var current) || !ReferenceEquals(current, source))
            return;
        if (!selecting)
        {
            DoneChanged?.Invoke(item, enabled);
            return;
        }
        bool changed = enabled ? selected.Add(item) : selected.Remove(item);
        if (changed)
            RefreshTaskNavigation();
    }

    public void EndSelection()
    {
        selecting = false;
        selected.Clear();
        Render();
    }

    private void SelectVisibleTasks()
    {
        if (!selecting) return;
        ApplySearch();
        selected.UnionWith(rowOrder);
        foreach (var row in taskRows.Values)
            row.Check.IsChecked = true;
        RefreshTaskNavigation();
    }

    private void FillBatchMenu(ContextMenu menu)
    {
        menu.Items.Add(Menu("选择当前可见的任务", SelectVisibleTasks, gesture: "Ctrl+A"));
        if (selected.Count > 0)
        {
            var targets = selected.ToArray();
            menu.Items.Add(Menu($"将 {targets.Length} 项移到回收站", () =>
            {
                ApplySearch();
                if (selecting && selected.SetEquals(targets))
                    BatchDeleteRequested?.Invoke(targets);
            }));
        }
        menu.Items.Add(Menu("结束选择", EndSelection));
    }

    private string TaskSummary(TodoItem item)
    {
        var steps = item.Details.Steps;
        var reminder = item.Details.Reminder;
        var tags = item.Details.Tags;
        // 普通任务没有这些字段时直接返回，避免每次渲染都分配一个空列表。
        if (steps is not { Length: > 0 } && reminder is null &&
            item.Details.Repeat == TaskRepeat.None && item.Details.Memo is null &&
            tags is not { Length: > 0 })
            return "";
        var parts = new List<string>();
        if (steps is { Length: > 0 }) parts.Add($"{steps.Count(step => step.Done)}/{steps.Length} 步");
        if (reminder is { } at) parts.Add("提醒 " + at.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture));
        if (item.Details.Repeat != TaskRepeat.None) parts.Add("重复");
        if (item.Details.Memo is not null) parts.Add("备注");
        if (tags is { Length: > 0 }) parts.AddRange(tags.Select(tag => "#" + tag));
        return string.Join(" · ", parts);
    }

    private static Grid Watermark(TextBox input, string display)
    {
        var grid = new Grid();
        grid.Children.Add(input);
        var hint = Label(display, 13, "MutedBrush");
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.Margin = new Thickness(input.Padding.Left + input.BorderThickness.Left, 0,
            input.Padding.Right + input.BorderThickness.Right, 0);
        hint.TextTrimming = TextTrimming.CharacterEllipsis;
        hint.IsHitTestVisible = false;
        grid.Children.Add(hint);
        void UpdateHint() => hint.Visibility = input.Text.Length == 0 && !input.IsKeyboardFocusWithin
            ? Visibility.Visible : Visibility.Collapsed;
        input.TextChanged += (_, _) => UpdateHint();
        input.IsKeyboardFocusWithinChanged += (_, _) => UpdateHint();
        UpdateHint();
        return grid;
    }

    private static ContextMenu CreateMenu() =>
        new() { Style = (Style)Application.Current.FindResource("SoftMenu") };

    private static Separator MenuDivider() => new() { Style = (Style)Application.Current.FindResource("SoftMenuDivider") };

    private static MenuItem MenuBranch(string label, string? icon)
    {
        var header = Ui.Text(label);
        header.TextTrimming = TextTrimming.CharacterEllipsis;
        var item = new MenuItem { Header = header, Style = (Style)Application.Current.FindResource("SoftMenuItem") };
        item.AutomationName(label);
        if (icon is not null) item.Icon = Ui.Glyph(icon);
        return item;
    }

    private static MenuItem Menu(string label, Action action, bool check = false, string? icon = null,
        string gesture = "")
    {
        var item = MenuBranch(label, icon);
        item.IsCheckable = check;
        item.IsChecked = check;
        if (gesture.Length > 0)
        {
            item.InputGestureText = gesture;
            AutomationProperties.SetAcceleratorKey(item, gesture);
        }
        item.Click += (_, _) => action();
        return item;
    }
}
