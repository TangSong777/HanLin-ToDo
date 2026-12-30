using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal sealed partial class NoteView : DesktopNoteView
{
    private const int CompletedRowLimit = 200;
    private const int TrashRowLimit = 200;
    private const double RowHandleWidth = 22;
    private const double RowIconWidth = 28;
    private const double RowHeaderHeight = 30;
    private static readonly Thickness RowTitlePadding = new(4, 0, 2, 0);
    private readonly Button pendingButton;
    private readonly Button completedButton;
    private readonly Button expandAllButton;
    private readonly Button textNoteButton;
    private readonly RotateTransform expandAllRotation;
    private readonly ScrollViewer taskScroll;
    private readonly StackPanel taskList = new() { Margin = new Thickness(11, 2, 11, 6) };
    private readonly StackPanel pending = new();
    private readonly StackPanel completed = new();
    private readonly TextBlock notice = Label("", 12, "OverdueBrush");
    private readonly TextBlock taskCount = Label("", 12, "MutedBrush");
    private TodoSnapshot snapshot = new("", []);
    private NotePreferences settings = new();
    private CaptureWindow? editWindow;
    private readonly HashSet<string> expandedDetails = new(StringComparer.Ordinal);
    private readonly HashSet<string> detailKeys = new(StringComparer.Ordinal);
    // Keep the task key even when a refresh replaces the heading between clicks.
    private (string Key, Point Position, int Timestamp)? pendingDetailClick;
    private DateTime lastRender;
    private DateTime? nextTimedDeadline;
    private bool initialized;
    private bool loadedTasks;
    private bool deferredRowRefresh;
    // Retain collapsed rows only while refining a query on the same task snapshot.
    private Dictionary<string, TaskRow>? filteredRows;
    private bool compactRows;
    private bool pendingExpanded = true;
    private bool completedViewExpanded = true;
    private bool searchPendingExpanded = true;
    private bool searchCompletedExpanded = true;
    private readonly HashSet<string> enteringRows = [];
    private readonly List<TodoItem> rowOrder = [];
    // Refresh the shared row styles only when the theme changes.
    private (int Version, Style Check, Style Row)? rowStyles;

    public event Action? SettingsRequested;
    public event Action? TextNoteRequested;
    public event Action? CompletedRequested;
    public event Action<TodoItem, bool>? DoneChanged;
    public Func<TodoItem, TodoDraft, string?>? SaveEdit { get; set; }
    // 工作目录；附件记录里存的是相对这里的路径。
    public string Workspace { get; set; } = "";
    public bool IsEditingTask => editWindow is not null;
    public bool IsPickerOpen => quickDate.IsDropDownOpen || quickTime.IsDropDownOpen;

    public NoteView() : base("待办")
    {
        Layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        Layout.RowDefinitions.Add(new() { Height = GridLength.Auto });

        expandAllButton = Ui.Button("全部展开补充信息", ToggleAllDetails, "chevron");
        expandAllButton.Visibility = Visibility.Collapsed;
        var expandGlyph = (FrameworkElement)expandAllButton.Content;
        expandGlyph.RenderTransformOrigin = new Point(0.5, 0.5);
        expandAllRotation = new RotateTransform();
        expandGlyph.RenderTransform = expandAllRotation;
        HeaderActions.Children.Insert(0, expandAllButton);
        textNoteButton = Ui.Button("新建文本便签", () => TextNoteRequested?.Invoke(), "file");
        HeaderActions.Children.Add(textNoteButton);
        HeaderActions.Children.Add(Ui.Button("设置", () => SettingsRequested?.Invoke(), "settings"));

        var taskInput = CreateTaskInput();
        Grid.SetRow(taskInput, 1);
        Layout.Children.Add(taskInput);

        pendingButton = CreateGroupButton("待办", () =>
        {
            if (SearchQuery.Length > 0)
                searchPendingExpanded = !searchPendingExpanded;
            else
                pendingExpanded = !pendingExpanded;
            Render();
        });
        taskList.Children.Add(pendingButton);
        pending.AutomationName("未完成任务");
        taskList.Children.Add(pending);
        AddTextNoteGroup();
        completedButton = CreateGroupButton("已完成", () =>
        {
            if (SearchQuery.Length > 0)
            {
                searchCompletedExpanded = !CompletedExpanded;
                Render();
            }
            else if (ActiveView == TodoViews.Completed)
            {
                completedViewExpanded = !completedViewExpanded;
                Render();
            }
            else
                CompletedRequested?.Invoke();
        });
        taskList.Children.Add(completedButton);
        taskList.Children.Add(completed);
        RenderOptions.SetClearTypeHint(taskList, ClearTypeHint.Enabled);
        taskScroll = new ScrollViewer
        {
            Style = (Style)Application.Current.FindResource("NoteScroll"),
            Content = taskList,
            Focusable = false,
            PanningMode = PanningMode.VerticalOnly,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        taskScroll.SizeChanged += (_, args) =>
        {
            bool compact = args.NewSize.Width < 210;
            if (compact == compactRows)
                return;
            compactRows = compact;
            taskList.Margin = compact ? new Thickness(5, 2, 5, 6) : new Thickness(11, 2, 11, 6);
            foreach (var row in taskRows.Values)
                UpdateHandleColumn(row);
        };
        var taskArea = new Grid { Margin = new Thickness(0, 0, 7, 0) };
        taskArea.Children.Add(taskScroll);
        taskArea.Children.Add(rowDragLayer);
        Grid.SetRow(taskArea, 2);
        Layout.Children.Add(taskArea);
        rowReorderTimer.Tick += (_, _) => ScrollRowDrag();
        PreviewMouseDown += (_, args) =>
        {
            if (pendingDetailClick is not { } click)
                return;
            if (args.ChangedButton == MouseButton.Left)
            {
                for (var element = args.OriginalSource as DependencyObject; element is not null; element = InputParent(element))
                    if (element is DetailHeading heading && heading.Key == click.Key)
                        return;
            }
            pendingDetailClick = null;
        };
        PreviewKeyDown += (_, _) => pendingDetailClick = null;
        taskScroll.PreviewMouseWheel += (_, _) =>
        {
            pendingDetailClick = null;
            taskList.MinHeight = 0;
        };
        taskScroll.MouseLeave += (_, _) => taskList.MinHeight = 0;
        taskScroll.AddHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler((_, _) =>
        {
            // ButtonBase releases capture before raising Click.
            if (deferredRowRefresh)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshDeferredRows));
        }), handledEventsToo: true);
        taskScroll.ScrollChanged += (_, args) =>
        {
            if (args.OriginalSource != taskScroll)
                return;
            if (args.VerticalChange != 0 || args.ViewportHeightChange != 0)
                taskList.MinHeight = 0;
            if (rowDragPreview is not null)
                ContinueRowDrag();
        };

        notice.Margin = new Thickness(4, 0, 6, 0);
        notice.TextWrapping = TextWrapping.Wrap;
        notice.TextTrimming = TextTrimming.CharacterEllipsis;
        notice.Visibility = Visibility.Collapsed;
        var footer = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(ResizeGrip, Dock.Right);
        footer.Children.Add(ResizeGrip);
        var navigation = CreateTaskNavigation();
        DockPanel.SetDock(navigation, Dock.Left);
        footer.Children.Add(navigation);
        taskCount.Margin = new Thickness(4, 0, 0, 0);
        var status = new Grid { VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
        status.Children.Add(taskCount);
        status.Children.Add(notice);
        notice.IsVisibleChanged += (_, _) => taskCount.Visibility = notice.Visibility == Visibility.Visible
            ? Visibility.Hidden : Visibility.Visible;
        footer.Children.Add(status);
        footer.SizeChanged += (_, args) =>
        {
            // Reserve room for the search button and resize grip on narrow cards.
            bool wasCompact = viewLabel.MaxWidth < 56;
            viewLabel.MaxWidth = Math.Clamp(args.NewSize.Width - 75, 24, 92);
            if (wasCompact != (viewLabel.MaxWidth < 56))
                RefreshTaskNavigation();
        };
        var footerBand = MakeFooter(footer);
        Grid.SetRow(footerBand, 3);
        Layout.Children.Add(footerBand);

        undoToast = CreateUndoToast();
        Grid.SetRowSpan(undoToast, Layout.RowDefinitions.Count);
        Layout.Children.Add(undoToast);
        footerBand.SizeChanged += (_, args) => undoToast.Margin = new Thickness(12, 0, 12, args.NewSize.Height + 6);
        undoTimer.Tick += (_, _) => ShowUndo(null);
    }

    public void SetTextNoteShortcut(string? shortcut) => textNoteButton.ToolTip = shortcut is null
        ? "新建文本便签" : $"新建文本便签 ({shortcut})";

    private static Button CreateGroupButton(string title, Action toggle)
    {
        var button = Ui.Button(title, toggle);
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.SetResourceReference(Control.ForegroundProperty, "MutedBrush");
        button.SetResourceReference(Control.FontSizeProperty, "NoteSize13");
        button.Margin = new Thickness(0, 3, 0, 0);
        return button;
    }

    private static void LabelGroup(Button button, string title, int count, bool expanded)
    {
        string label = $"{title} {count}";
        button.Content = (expanded ? "⌄" : "›") + "  " + label;
        button.AutomationName((expanded ? "折叠" : "展开") + label);
    }

    private bool CompletedExpanded => SearchQuery.Length > 0 ? searchCompletedExpanded
        : ActiveView == TodoViews.Completed ? completedViewExpanded : settings.ShowCompleted;

    public void ExpandCompletedView()
    {
        if (completedViewExpanded)
            return;
        completedViewExpanded = true;
        Render();
    }

    public void Apply(NotePreferences preferences)
    {
        var previous = settings;
        settings = preferences;
        NoteTheme theme = preferences.Theme;
        ApplyAppearance(preferences);
        if (!initialized || previous.Theme.Size != theme.Size || previous.Theme.Scale != theme.Scale
            || previous.Theme.Padding != theme.Padding)
            RefreshTypography(theme);
        else if (previous.ShowCompleted != settings.ShowCompleted || previous.TaskView != settings.TaskView
            || previous.Sort != settings.Sort)
            Render();
        initialized = true;
    }

    protected override void RefreshTypography(NoteTheme theme)
    {
        UpdateTextNoteLayout();
        Render();
    }

    public void UpdateTasks(TodoSnapshot next)
    {
        if (selected.Count > 0)
        {
            static (string? Id, int Offset, string Line) Key(TodoItem item) =>
                item.Details.Id is { } id ? (id, 0, "") : (null, item.Offset, item.Line);
            var selection = selected.Select(Key).ToHashSet();
            selected.Clear();
            selected.UnionWith(next.Items.Where(item => selection.Contains(Key(item))));
        }
        var prior = snapshot;
        snapshot = next;
        // 同一个快照（例如已完成任务再次勾选）没有必要整表重建。
        if (loadedTasks && ReferenceEquals(prior, next) && !deferredRowRefresh)
            return;
        filteredRows = null;
        if (prior.Items.Count > 0 && SearchQuery.Length == 0)
        {
            // Only tasks that really arrived are animated in; a fresh window or filtered list stays calm.
            var known = prior.Items.Select(item => item.Details.Id).OfType<string>().ToHashSet();
            foreach (var item in next.Items)
                if (item.Details.Id is { } id && !known.Contains(id))
                    enteringRows.Add(id);
        }
        if (CanRefreshRows)
        {
            Render(reuseRows: true);
            if (loadedTasks || prior.Items.Count == 0 && next.Items.Count == 1)
                AnimateTaskChanges(prior);
        }
        else
        {
            deferredRowRefresh = true;
        }
        loadedTasks = true;
    }

    private bool CanRefreshRows => !IsPickerOpen && !taskScroll.IsMouseCaptureWithin;

    private void RefreshDeferredRows()
    {
        if (deferredRowRefresh && CanRefreshRows)
            Render(reuseRows: true);
    }

    public void RefreshTime()
    {
        DateTime now = DateTime.Now;
        if (now.Date != lastRender.Date || now < lastRender ||
            nextTimedDeadline is { } deadline && now >= deadline)
            deferredRowRefresh = true;
        RefreshDeferredRows();
    }

    public override void ShowNotice(string? message)
    {
        if (message is null)
        {
            if (notice.Visibility == Visibility.Visible)
                Ui.FadeOutAndCollapse(notice);
            return;
        }
        bool wasHidden = notice.Visibility != Visibility.Visible;
        notice.Text = message;
        notice.ToolTip = message;
        notice.Visibility = Visibility.Visible;
        if (wasHidden)
            Ui.Fade(notice, 0, 1, 160);
    }

    public override void ClearNotice(string message)
    {
        if (notice.Text == message)
            ShowNotice(null);
    }

    private void Render(bool reuseRows = false, bool searchChanged = false)
    {
        var previousFilter = filteredRows;
        filteredRows = null;
        var oldFocus = Keyboard.FocusedElement as CheckBox;
        var oldRows = oldFocus is null ? [] : taskRows.ToArray();
        int focusedIndex = Array.FindIndex(oldRows, row => ReferenceEquals(row.Value.Check, oldFocus));
        deferredRowRefresh = false;
        var now = DateTime.Now;
        Dictionary<string, TaskRow>? reusable = null;
        if (reuseRows && !selecting && rowStyles?.Version == Ui.ThemeVersion &&
            now.Date == lastRender.Date && now >= lastRender && (nextTimedDeadline == null || now < nextTimedDeadline))
        {
            reusable = searchChanged && previousFilter != null
                ? previousFilter : new(taskRows.Count, StringComparer.Ordinal);
            foreach (var (item, row) in taskRows)
            {
                // Expanded details own controls bound to a particular file or task.
                if (row.Face.ContextMenu?.IsOpen != true && !HasInlineDetails(item))
                    reusable.TryAdd(item.Line, row);
            }
        }
        lastRender = now;
        nextTimedDeadline = null;
        foreach (var item in snapshot.Items)
        {
            if (!item.Done && item.Due is { Time: not null } due && due.At > lastRender &&
                (nextTimedDeadline is null || due.At < nextTimedDeadline))
                nextTimedDeadline = due.At;
        }
        if (rowStyles is not { } cached || cached.Version != Ui.ThemeVersion)
            rowStyles = (Ui.ThemeVersion,
                (Style)Application.Current.FindResource("SoftCheck"),
                (Style)Application.Current.FindResource("SoftTaskRow"));
        taskList.MinHeight = 0;
        detailKeys.Clear();
        ClearRowDrag();
        SetAttachmentHover(null);
        Ui.DismissToolTip(taskScroll);
        taskRows.Clear();
        rowOrder.Clear();

        string query = SearchQuery;
        string view = ActiveView;
        bool trash = view == TodoViews.Trash && query.Length == 0;
        pendingButton.Visibility = completedButton.Visibility = trash ? Visibility.Collapsed : Visibility.Visible;
        UpdateTextNoteDisclosure();
        if (trash)
        {
            selected.Clear();
            RefreshTaskNavigation();
            pending.Children.Clear();
            completed.Children.Clear();
            RenderTrash();
            UpdateExpandAllButton();
            if (focusedIndex >= 0)
                viewButton.Focus();
            return;
        }
        var visible = VisibleTasks();
        var remaining = visible.Where(item => !item.Done).ToArray();
        var finished = visible.Where(item => item.Done).ToArray();
        bool reorder = CanReorder;
        var pendingRows = new List<UIElement>();
        var completedRows = new List<UIElement>();
        taskCount.Text = query.Length > 0 || view == TodoViews.Completed ? $"{visible.Length} 项" : $"{remaining.Length} 项";
        taskCount.Visibility = Visibility.Visible;
        bool showPending = query.Length > 0 ? searchPendingExpanded : pendingExpanded;
        LabelGroup(pendingButton, "待办", remaining.Length, showPending);
        if (showPending && remaining.Length == 0)
        {
            var empty = Label(query.Length == 0 ? "暂无待办" : "没有匹配的待办", 13, "MutedBrush");
            empty.Margin = new Thickness(6, 12, 6, 10);
            pendingRows.Add(empty);
        }
        if (showPending)
            foreach (var item in remaining)
                pendingRows.Add(RowFor(item, reusable, reorder));

        LabelGroup(completedButton, "已完成", finished.Length, CompletedExpanded);
        if (CompletedExpanded)
        {
            // 展开“已完成”时只铺最近 200 条，避免几千条归档任务拖慢每次刷新。
            var recent = query.Length > 0 || view == TodoViews.Completed || finished.Length <= CompletedRowLimit
                ? finished
                : finished[^CompletedRowLimit..];
            foreach (var item in recent)
                completedRows.Add(RowFor(item, reusable, reorder));
            if (recent.Length < finished.Length)
            {
                var hint = Label("仅显示最近 " + CompletedRowLimit + " 条已完成，共 " + finished.Length + " 条。", 11, "MutedBrush");
                hint.Margin = new Thickness(6, 2, 6, 6);
                completedRows.Add(hint);
            }
            if (finished.Length == 0)
            {
                var empty = Label(query.Length == 0 ? "暂无已完成待办" : "没有匹配的已完成待办", 13, "MutedBrush");
                empty.Margin = new Thickness(6, 4, 6, 7);
                completedRows.Add(empty);
            }
        }
        // Filters, folded groups and the archive limit can all hide earlier selections.
        if (selected.Count != 0)
            selected.IntersectWith(rowOrder);
        RefreshTaskNavigation();
        if (searchChanged && query.Length > 0 && reusable is { Count: > 0 })
            filteredRows = reusable;
        var hidden = filteredRows?.Values.Select(row => row.Face).ToHashSet();
        SetRows(pending.Children, pendingRows, hidden);
        SetRows(completed.Children, completedRows, hidden);
        UpdateExpandAllButton();
        if (focusedIndex >= 0)
            RestoreTaskCheckFocus(oldRows[focusedIndex].Key, focusedIndex);
    }

    // Keep the common prefix and suffix attached to the visual tree, including
    // when an insertion changes every subsequent source offset.
    private static void SetRows(UIElementCollection children, List<UIElement> rows, HashSet<Border>? hidden)
    {
        // Keep filtered rows attached while the query changes. Visible rows
        // alone participate in keyboard navigation, selection and actions.
        if (hidden != null)
        {
            int next = 0;
            var desired = new List<UIElement>(rows.Count + children.Count);
            foreach (UIElement child in children)
            {
                if (child is Border face && hidden.Contains(face))
                {
                    face.Visibility = Visibility.Collapsed;
                    desired.Add(face);
                }
                else if (next < rows.Count && rows[next] == child)
                    desired.Add(rows[next++]);
            }
            desired.AddRange(rows.Skip(next));
            rows = desired;
        }
        int first = 0, tail = 0;
        int limit = Math.Min(children.Count, rows.Count);
        while (first < limit && children[first] == rows[first]) first++;
        while (first + tail < limit && children[children.Count - tail - 1] == rows[rows.Count - tail - 1]) tail++;
        int remove = children.Count - first - tail;
        if (remove > 0) children.RemoveRange(first, remove);
        for (int i = first; i < rows.Count - tail; i++) children.Insert(i, rows[i]);
    }

    private void RestoreTaskCheckFocus(TodoItem previous, int previousIndex)
    {
        var rows = taskRows.ToArray();
        int same = Array.FindIndex(rows, row => row.Key.Done == previous.Done &&
            (previous.Details.Id is { } id ? row.Key.Details.Id == id :
                row.Key.Line == previous.Line && row.Key.Offset == previous.Offset));
        Control target = rows.Length > 0 ? rows[same >= 0 ? same : Math.Min(previousIndex, rows.Length - 1)].Value.Check
            : completedButton.Visibility == Visibility.Visible ? completedButton : quickInput;
        target.Focus();
    }

    private Thickness RowHeaderMargin => new(0, settings.Theme.Padding * TypeSizes.Scale / 100.0, 0, settings.Theme.Padding * TypeSizes.Scale / 100.0);

    private Grid CreateRowHeader()
    {
        var grid = new Grid { MinHeight = RowHeaderHeight, Margin = RowHeaderMargin };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(RowHandleWidth) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(RowIconWidth) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        return grid;
    }

    private Border RowFor(TodoItem item, Dictionary<string, TaskRow>? reusable, bool reorder)
    {
        TaskRow row;
        if (reusable != null && reusable.Remove(item.Line, out var old) && old.Check.IsChecked == item.Done &&
            (old.Item == item || old.Item with { Offset = item.Offset } == item))
        {
            row = old;
            row.Item = item;
        }
        else row = MakeRow(item);
        if (row.Face.Visibility == Visibility.Collapsed)
            row.Face.Visibility = Visibility.Visible;
        UpdateReorderHandle(row, reorder);
        taskRows.Add(item, row);
        rowOrder.Add(item);
        return row.Face;
    }

    private TaskRow MakeRow(TodoItem item)
    {
        var grid = CreateRowHeader();
        var task = new TaskRow(item, grid);
        var check = task.Check;
        check.Style = rowStyles!.Value.Check;
        check.IsChecked = selecting ? selected.Contains(item) : item.Done;
        AutomationProperties.SetName(check, (selecting ? "选择 " : item.Done ? "取消完成 " : "完成 ") + item.Title);
        check.Checked += (_, _) => SetRowSelectionOrDone(task, true);
        check.Unchecked += (_, _) => SetRowSelectionOrDone(task, false);
        check.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.None && args.Key is Key.Up or Key.Down)
            {
                args.Handled = true;
                MoveRowFocus(task.Item, args.Key == Key.Up ? -1 : 1);
            }
            else
                HandleTaskRowShortcut(task.Item, args);
        };
        Grid.SetColumn(check, 1);
        grid.Children.Add(check);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var heading = new DetailHeading(item) { Padding = RowTitlePadding, Child = text };
        Grid.SetColumn(heading, 2);
        grid.Children.Add(heading);
        var title = Ui.Text(item.Title, TypeSizes.Body, item.Done ? "MutedBrush" : "InkBrush");
        title.TextWrapping = TextWrapping.Wrap;
        if (item.Done)
            title.TextDecorations = TextDecorations.Strikethrough;
        text.Children.Add(title);

        if (!item.Done && item.Due is { } due)
        {
            bool overdue = due.IsOverdue(lastRender);
            string date = due.Date == DateOnly.FromDateTime(lastRender) ? "今天" : due.Date.ToString("MM/dd", CultureInfo.InvariantCulture);
            if (due.Time is { } clock)
                date += " " + clock.ToString("HH:mm", CultureInfo.InvariantCulture);
            var time = Ui.Text(overdue ? "逾期 · " + date : date, TypeSizes.Detail,
                overdue ? "OverdueBrush" : "MutedBrush");
            if (overdue)
            {
                var chip = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(5, 0, 5, 1),
                    Margin = new Thickness(-1, 2, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = time
                };
                chip.SetResourceReference(BackgroundProperty, "TintBrush");
                text.Children.Add(chip);
            }
            else
                text.Children.Add(time);
        }

        var metadata = TaskSummary(item);
        if (metadata.Length > 0)
        {
            var extra = Ui.Text(metadata, TypeSizes.Summary, "MutedBrush");
            extra.TextWrapping = TextWrapping.Wrap;
            text.Children.Add(extra);
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 0, 0)
        };
        var body = new StackPanel();
        body.Children.Add(grid);
        if (!selecting && HasInlineDetails(item))
        {
            detailKeys.Add(DetailKeyOf(item));
            AddInlineDetails(item, heading, actions, body);
        }
        Grid.SetColumn(actions, 3);
        grid.Children.Add(actions);

        var feedback = task.Feedback;
        feedback.SetResourceReference(BackgroundProperty, "TintBrush");
        var rowContent = new Grid();
        rowContent.Children.Add(feedback);
        var attachmentTarget = new Border
        {
            CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1.5),
            Opacity = 0, IsHitTestVisible = false
        };
        attachmentTarget.SetResourceReference(BackgroundProperty, "TintBrush");
        attachmentTarget.SetResourceReference(BorderBrushProperty, "AccentBrush");
        rowContent.Children.Add(attachmentTarget);
        rowContent.Children.Add(body);
        var row = task.Face;
        row.Child = rowContent;
        row.Style = rowStyles.Value.Row;
        row.SetResourceReference(BorderBrushProperty, "LineBrush");
        if (!selecting)
        {
            var menu = CreateMenu();
            menu.MaxWidth = 276;
            row.ContextMenu = menu;
            row.ContextMenuOpening += (_, _) => PopulateItemMenu(menu, task.Item);
            menu.KeyDown += (_, args) => HandleTaskRowShortcut(task.Item, args, menu);
        }
        EnableAttachmentDrop(task, attachmentTarget);
        if (SearchQuery.Length == 0 && item.Details.Id is { } id && enteringRows.Remove(id))
        {
            row.Opacity = 0;
            row.Loaded += AnimateEntry;
            void AnimateEntry(object sender, RoutedEventArgs e)
            {
                row.Loaded -= AnimateEntry;
                Ui.SlideFadeIn(row);
            }
        }
        return task;
    }

    // 复选框上的上下键在行之间移动。
    private void MoveRowFocus(TodoItem item, int delta)
    {
        int index = rowOrder.IndexOf(item);
        if (index < 0)
            return;
        int next = index + delta;
        if (next < 0 && searchRow.Visibility == Visibility.Visible)
            ShowSearch();
        else if (next >= 0 && next < rowOrder.Count)
            taskRows[rowOrder[next]].Check.Focus();
    }

    private sealed class DetailHeading(TodoItem item) : Border
    {
        public string Key { get; } = DetailKeyOf(item);
    }

    private static string DetailKeyOf(TodoItem item) =>
        item.Details.Id ?? item.Offset.ToString(CultureInfo.InvariantCulture) + ":" + item.Line;

    // 一键展开/收起当前列表里所有带补充信息的任务。
    private void ToggleAllDetails()
    {
        if (detailKeys.Count == 0)
            return;
        bool expanded = detailKeys.All(expandedDetails.Contains);
        foreach (string key in detailKeys)
        {
            if (expanded)
                expandedDetails.Remove(key);
            else
                expandedDetails.Add(key);
        }
        Render();
    }

    private void UpdateExpandAllButton()
    {
        if (detailKeys.Count == 0)
        {
            expandAllButton.Visibility = Visibility.Collapsed;
            return;
        }
        expandAllButton.Visibility = Visibility.Visible;
        bool expanded = detailKeys.All(expandedDetails.Contains);
        expandAllRotation.Angle = expanded ? 180 : 0;
        string label = expanded ? "全部收起补充信息" : "全部展开补充信息";
        expandAllButton.ToolTip = label;
        expandAllButton.AutomationName(label);
    }

    // 没有补充信息、附件或链接的任务不生成折叠面板，列表里绝大多数普通任务因此少建一整棵视觉树。
    private static bool HasInlineDetails(TodoItem item) =>
        item.Details.Info?.Any(entry => entry is not null &&
            !string.IsNullOrWhiteSpace(entry.Name) && !string.IsNullOrWhiteSpace(entry.Value)) == true
        || item.Details.Files is { Length: > 0 }
        || item.Details.Attachments?.Any(link => !string.IsNullOrWhiteSpace(link)) == true;

    private void AddInlineDetails(TodoItem item, DetailHeading heading, StackPanel actions, StackPanel body)
    {
        var entries = (item.Details.Info ?? []).Where(entry => entry is not null
            && !string.IsNullOrWhiteSpace(entry.Name) && !string.IsNullOrWhiteSpace(entry.Value)).ToArray();
        var files = item.Details.Files ?? [];
        var links = (item.Details.Attachments ?? []).Where(link => !string.IsNullOrWhiteSpace(link)).ToArray();

        var panel = new Border
        {
            CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 6, 8, 7),
            Margin = new Thickness(50, 2, 1, 5)
        };
        panel.SetResourceReference(BackgroundProperty, "TintBrush");
        string key = heading.Key;
        bool expanded = expandedDetails.Contains(key);
        var glyph = Ui.Glyph("chevron");
        glyph.Width = glyph.Height = 11;
        glyph.RenderTransformOrigin = new Point(0.5, 0.5);
        var rotation = new RotateTransform();
        glyph.RenderTransform = rotation;
        var expand = new Button
        {
            Style = (Style)Application.Current.FindResource("SoftButton"),
            Content = glyph, Width = 22, Height = 22, MinHeight = 0,
            Margin = new Thickness(0, 0, 3, 0), Padding = new Thickness(0)
        };
        expand.SetResourceReference(Control.ForegroundProperty, "InkBrush");
        expand.Click += (_, _) => Toggle();

        void Toggle()
        {
            pendingDetailClick = null;
            if (expanded && taskScroll.VerticalOffset > 0 && (heading.IsMouseOver || expand.IsMouseOver))
            {
                // At the bottom of the list, collapsing would otherwise clamp the offset and move the arrow.
                Thickness margin = taskList.Margin;
                double extent = taskScroll.VerticalOffset + taskScroll.ViewportHeight;
                taskList.MinHeight = Math.Max(0, Math.Ceiling(extent - margin.Top - margin.Bottom));
            }
            expanded = !expanded;
            if (expanded)
                expandedDetails.Add(key);
            else
                expandedDetails.Remove(key);
            Refresh();
        }

        void Refresh()
        {
            if (expanded && panel.Child is null)
            {
                var content = new StackPanel();
                foreach (var entry in entries)
                {
                    var field = new StackPanel { Margin = new Thickness(0, content.Children.Count == 0 ? 0 : 6, 0, 0) };
                    field.Children.Add(SelectableInfoText(item, "补充信息名称", entry.Name, TypeSizes.At(8.25), "MutedBrush"));
                    var value = SelectableInfoText(item, "补充信息内容：" + entry.Name,
                        entry.Value, TypeSizes.Secondary, "InkBrush");
                    value.Margin = new Thickness(0, 1, 0, 0);
                    field.Children.Add(value);
                    content.Children.Add(field);
                }
                if (files.Length + links.Length > 0)
                    AddInlineAttachments(content, files, links);
                if (content.Children.Count == 0)
                    content.Children.Add(Label("暂无补充信息或附件", 12, "MutedBrush"));
                panel.Child = content;
            }
            panel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            string label = expanded ? "收起补充信息" : "展开补充信息";
            expand.ToolTip = label;
            expand.AutomationName(label + " " + item.Title);
            rotation.Angle = expanded ? 180 : 0;
        }
        heading.Background = Brushes.Transparent;
        heading.Focusable = true;
        heading.AutomationName("待办详情 " + item.Title);
        heading.MouseLeftButtonDown += (_, args) =>
        {
            if (IsDetailDoubleClick(heading, args))
            {
                args.Handled = true;
                Toggle();
            }
        };
        heading.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || args.IsRepeat)
                return;
            args.Handled = true;
            Toggle();
        };
        Refresh();
        actions.Children.Add(expand);
        body.Children.Add(panel);
    }

    private bool IsDetailDoubleClick(DetailHeading heading, MouseButtonEventArgs args)
    {
        // Windows measures the distance between clicks in screen pixels.
        Point position = heading.PointToScreen(args.GetPosition(heading));
        if (pendingDetailClick is { } click && click.Key == heading.Key)
        {
            var range = System.Windows.Forms.SystemInformation.DoubleClickSize;
            int delay = System.Windows.Forms.SystemInformation.DoubleClickTime;
            uint elapsed = unchecked((uint)(args.Timestamp - click.Timestamp));
            var dpi = VisualTreeHelper.GetDpi(heading);
            const double pointerTolerance = 8;
            if (elapsed <= delay &&
                Math.Abs(position.X - click.Position.X) <= Math.Max(range.Width, pointerTolerance * dpi.DpiScaleX) &&
                Math.Abs(position.Y - click.Position.Y) <= Math.Max(range.Height, pointerTolerance * dpi.DpiScaleY))
                return true;
        }
        pendingDetailClick = (heading.Key, position, args.Timestamp);
        return false;
    }

    private TextBox SelectableInfoText(TodoItem item, string label, string text, double size, string brush)
    {
        var box = Ui.Input(label, text);
        box.IsReadOnly = true;
        box.TextWrapping = TextWrapping.Wrap;
        box.AcceptsReturn = true;
        box.FontSize = size;
        box.MinHeight = 0;
        box.BorderThickness = new Thickness(0);
        box.Padding = new Thickness(0);
        box.Background = Brushes.Transparent;
        box.SelectionOpacity = 0.42;
        box.SetResourceReference(Control.ForegroundProperty, brush);
        box.SetResourceReference(TextBoxBase.SelectionBrushProperty, "AccentBrush");
        var menu = CreateMenu();
        menu.MaxWidth = 276;
        box.ContextMenu = menu;
        menu.KeyDown += (_, args) => HandleTaskRowShortcut(item, args, menu);
        box.ContextMenuOpening += (_, _) =>
        {
            PopulateItemMenu(menu, item);
            string copyLabel = box.SelectionLength == 0 ? "复制这段文字" : "复制所选文字";
            menu.Items.Insert(0, Menu(copyLabel, () =>
            {
                if (box.SelectionLength == 0)
                    box.SelectAll();
                box.Copy();
            }, icon: "copy"));
            menu.Items.Insert(1, MenuDivider());
        };
        return box;
    }

    private void AnimateTaskChanges(TodoSnapshot prior)
    {
        var oldById = prior.Items.Where(item => item.Details.Id is not null).ToLookup(item => item.Details.Id);
        int animated = 0;
        foreach (var item in taskRows.Keys)
        {
            if (animated >= 4 || item.Details.Id is not { } id)
                continue;
            var before = oldById[id].ToArray();
            if (before.Length == 0 || before.Any(old => old.Done == item.Done))
                continue;
            ++animated;
            var row = taskRows[item];
            Ui.Fade(row.Feedback, 1, 0);
            if (before.Any(old => old.Done != item.Done))
                Ui.Bounce(row.Check);
        }
    }

    internal bool EditLinkedTask(Guid id)
    {
        var match = snapshot.Items.FirstOrDefault(item => Guid.TryParse(item.Details.Id, out var key) && key == id);
        if (match == null || editWindow != null) return false;
        BeginEdit(match);
        return editWindow != null;
    }

    private void BeginEdit(TodoItem item)
    {
        if (editWindow is null && SaveEdit is { } save)
        {
            editWindow = new CaptureWindow(settings.Theme, draft => save(item, draft), Workspace,
                new TodoDraft(item.Title, item.Due, item.Details), true);
            editWindow.Closed += (_, _) => editWindow = null;
            editWindow.Show();
        }
        editWindow?.FocusEditor();
    }
}

[Flags]
internal enum ResizeEdge
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8,
    TopLeft = Top | Left,
    TopRight = Top | Right,
    BottomLeft = Bottom | Left,
    BottomRight = Bottom | Right
}

internal static class Accessibility
{
    public static void AutomationName(this DependencyObject element, string name) =>
        AutomationProperties.SetName(element, name);
}
