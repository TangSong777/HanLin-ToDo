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
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal sealed partial class NoteView : Border
{
    public const int ShadowMargin = 9;
    private const int CompletedRowLimit = 200;
    private const int TrashRowLimit = 200;
    private readonly Border card;
    private readonly Border shadow;
    private readonly Border titleBand;
    private readonly Grid layout;
    private readonly Button lockButton;
    private readonly FrameworkElement dragGrip;
    private readonly FrameworkElement sizeGrip;
    private readonly Button completedButton;
    private readonly Button topMostButton;
    private readonly Button expandAllButton;
    private readonly RotateTransform expandAllRotation;
    private readonly ScrollViewer taskScroll;
    private readonly StackPanel taskList = new() { Margin = new Thickness(11, 2, 11, 6) };
    private readonly StackPanel pending = new();
    private readonly StackPanel completed = new();
    private readonly TextBlock notice = Ui.Text("", 12, "OverdueBrush");
    private readonly TextBlock taskCount = Ui.Text("", 12, "MutedBrush");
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
    private readonly HashSet<string> enteringRows = [];
    private readonly List<TodoItem> rowOrder = [];
    // 列表刷新会重建全部行，样式查一次就够；主题换了（Ui.ThemeVersion 变）再取。
    private (int Version, Style Check, Style Row)? rowStyles;

    public event Action? NewRequested;
    public event Action? SettingsRequested;
    public event Action? LockRequested;
    public event Action? TopMostRequested;
    public event Action? CompletedRequested;
    public event Action<TodoItem, bool>? DoneChanged;
    public Func<TodoItem, TodoDraft, string?>? SaveEdit { get; set; }
    public bool IsLocked => settings.Locked;
    // 工作目录；附件记录里存的是相对这里的路径。
    public string Workspace { get; set; } = "";
    public bool IsEditingTask => editWindow is not null;
    public bool IsPickerOpen => quickDate.IsDropDownOpen || quickTime.IsDropDownOpen;

    public NoteView()
    {
        Padding = new Thickness(ShadowMargin);
        Ui.ConfigureText(this);
        SetResourceReference(TextElement.ForegroundProperty, "InkBrush");

        var surface = new Grid();
        // Keep the shadow's intermediate render target outside the text subtree.
        shadow = new Border
        {
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { Color = Colors.Black, Opacity = 0.13, BlurRadius = 15, ShadowDepth = 2 }
        };
        shadow.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        surface.Children.Add(shadow);
        card = new Border { BorderThickness = new Thickness(1) };
        card.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(BorderBrushProperty, "EdgeBrush");
        RenderOptions.SetClearTypeHint(card, ClearTypeHint.Enabled);
        surface.Children.Add(card);
        Child = surface;
        // 点击空白处时释放键盘焦点，避免焦点描线停留在按钮上。
        PreviewMouseDown += (_, e) => FocusCues.ReleaseFocusOnBlank(this, e.OriginalSource);
        layout = new Grid();
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        card.Child = layout;

        var header = new DockPanel { LastChildFill = true, Height = 46, Margin = new Thickness(9, 0, 8, 0) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);
        actions.Children.Add(Ui.Button("新建待办", () => NewRequested?.Invoke(), "plus"));
        topMostButton = Ui.Button("置顶显示", () => TopMostRequested?.Invoke(), "pin");
        actions.Children.Add(topMostButton);
        expandAllButton = Ui.Button("全部展开补充信息", ToggleAllDetails, "chevron");
        expandAllButton.Visibility = Visibility.Collapsed;
        var expandGlyph = (FrameworkElement)expandAllButton.Content;
        expandGlyph.RenderTransformOrigin = new Point(0.5, 0.5);
        expandAllRotation = new RotateTransform();
        expandGlyph.RenderTransform = expandAllRotation;
        actions.Children.Add(expandAllButton);
        lockButton = Ui.Button("锁定位置和尺寸", () => LockRequested?.Invoke(), "unlock");
        actions.Children.Add(lockButton);
        actions.Children.Add(Ui.Button("设置", () => SettingsRequested?.Invoke(), "settings"));
        header.Children.Add(actions);

        var title = Ui.Heading("待办", NoteTheme.DefaultTextSize + 4);
        title.VerticalAlignment = VerticalAlignment.Center;
        var caption = new StackPanel { Orientation = Orientation.Horizontal };
        dragGrip = Ui.Glyph("grip");
        dragGrip.Width = 12;
        dragGrip.VerticalAlignment = VerticalAlignment.Center;
        dragGrip.Margin = new Thickness(0, 0, 3, 0);
        caption.Children.Add(dragGrip);
        caption.Children.Add(title);
        header.Children.Add(caption);
        titleBand = new Border { Child = header, BorderThickness = new Thickness(0, 0, 0, 1) };
        titleBand.SetResourceReference(BackgroundProperty, "HeaderBrush");
        titleBand.SetResourceReference(BorderBrushProperty, "LineBrush");
        layout.Children.Add(titleBand);
        Title = title;

        var taskInput = CreateTaskInput();
        Grid.SetRow(taskInput, 1);
        layout.Children.Add(taskInput);

        pending.AutomationName("未完成任务");
        taskList.Children.Add(pending);
        completedButton = Ui.Button("已完成", () => CompletedRequested?.Invoke());
        completedButton.HorizontalAlignment = HorizontalAlignment.Left;
        completedButton.SetResourceReference(Control.ForegroundProperty, "MutedBrush");
        completedButton.FontSize = 13;
        completedButton.Margin = new Thickness(0, 3, 0, 0);
        taskList.Children.Add(completedButton);
        taskList.Children.Add(completed);
        taskScroll = new ScrollViewer
        {
            Style = (Style)Application.Current.FindResource("NoteScroll"),
            Content = taskList,
            Focusable = false,
            PanningMode = PanningMode.VerticalOnly,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var taskArea = new Grid { Margin = new Thickness(0, 0, 7, 0) };
        taskArea.Children.Add(taskScroll);
        taskArea.Children.Add(taskDragLayer);
        Grid.SetRow(taskArea, 2);
        layout.Children.Add(taskArea);
        taskReorderTimer.Tick += (_, _) => ScrollTaskDrag();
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
            if (taskDragPreview is not null)
                ContinueTaskDrag();
        };

        notice.Margin = new Thickness(0, 3, 6, 4);
        notice.TextWrapping = TextWrapping.Wrap;
        notice.Visibility = Visibility.Collapsed;
        var footer = new DockPanel { LastChildFill = true, MinHeight = 27, Margin = new Thickness(14, 0, 6, 0) };
        sizeGrip = Ui.Glyph("resize");
        sizeGrip.VerticalAlignment = VerticalAlignment.Bottom;
        sizeGrip.Margin = new Thickness(4, 0, 0, 3);
        sizeGrip.ToolTip = "拖动调整便签大小";
        DockPanel.SetDock(sizeGrip, Dock.Right);
        footer.Children.Add(sizeGrip);
        var navigation = CreateTaskNavigation();
        DockPanel.SetDock(navigation, Dock.Left);
        footer.Children.Add(navigation);
        var status = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        status.Children.Add(taskCount);
        status.Children.Add(notice);
        footer.Children.Add(status);
        var footerBand = new Border { Child = footer, BorderThickness = new Thickness(0, 1, 0, 0) };
        footerBand.SetResourceReference(BorderBrushProperty, "LineBrush");
        Grid.SetRow(footerBand, 3);
        layout.Children.Add(footerBand);

        undoToast = CreateUndoToast();
        Grid.SetRowSpan(undoToast, layout.RowDefinitions.Count);
        layout.Children.Add(undoToast);
        footerBand.SizeChanged += (_, args) => undoToast.Margin = new Thickness(12, 0, 12, args.NewSize.Height + 6);
        undoTimer.Tick += (_, _) => ShowUndo(null);

        QueryCursor += (_, args) =>
        {
            if (!TryGetWindowDrag(args.OriginalSource, Mouse.GetPosition(this), out var edges))
                return;
            args.Cursor = edges switch
            {
                ResizeEdge.Left or ResizeEdge.Right => Cursors.SizeWE,
                ResizeEdge.Top or ResizeEdge.Bottom => Cursors.SizeNS,
                ResizeEdge.TopLeft or ResizeEdge.BottomRight => Cursors.SizeNWSE,
                ResizeEdge.TopRight or ResizeEdge.BottomLeft => Cursors.SizeNESW,
                _ => Cursors.SizeAll
            };
            args.Handled = true;
        };
    }

    private TextBlock Title { get; }

    public void Apply(NotePreferences preferences)
    {
        var previous = settings;
        settings = preferences;
        NoteTheme theme = preferences.Theme;
        if (!initialized || theme.Scale != previous.Theme.Scale || theme.Radius != previous.Theme.Radius)
        {
            double scale = theme.Scale / 100.0;
            layout.LayoutTransform = new ScaleTransform(scale, scale);
            shadow.CornerRadius = card.CornerRadius = new CornerRadius(theme.Radius);
            double innerRadius = Math.Max(0, theme.Radius - 1) / scale;
            titleBand.CornerRadius = new CornerRadius(innerRadius, innerRadius, 0, 0);
        }
        if (!initialized || theme.Font != previous.Theme.Font)
            TextElement.SetFontFamily(this, Ui.Resolve(theme.Font));
        if (!initialized || theme.Size != previous.Theme.Size)
        {
            TextElement.SetFontSize(this, theme.Size);
            Title.FontSize = theme.Size + 4;
        }
        if (!initialized || previous.Locked != settings.Locked)
        {
            dragGrip.Visibility = settings.Locked ? Visibility.Hidden : Visibility.Visible;
            sizeGrip.Visibility = settings.Locked ? Visibility.Collapsed : Visibility.Visible;
            string label = settings.Locked ? "位置和尺寸已锁定，点击解锁" : "锁定位置和尺寸";
            lockButton.ToolTip = label;
            lockButton.AutomationName(label);
            var icon = Ui.Glyph(settings.Locked ? "lock" : "unlock");
            icon.IsHitTestVisible = false;
            lockButton.Content = icon;
            if (initialized) Ui.FadeDecoration(icon, 0.55, 1);
            if (settings.Locked)
                lockButton.SetResourceReference(Control.BackgroundProperty, "TintBrush");
            else
                lockButton.Background = Brushes.Transparent;
        }
        if (!initialized || previous.Pinned != settings.Pinned)
        {
            string label = settings.Pinned ? "已置顶显示，点击取消" : "置顶显示";
            topMostButton.ToolTip = label;
            topMostButton.AutomationName(label);
            if (settings.Pinned)
                topMostButton.SetResourceReference(Control.BackgroundProperty, "TintBrush");
            else
                topMostButton.Background = Brushes.Transparent;
        }
        if (!initialized || previous.ShowCompleted != settings.ShowCompleted || previous.TaskView != settings.TaskView
            || previous.Sort != settings.Sort
            || previous.Theme.Size != theme.Size || previous.Theme.Padding != theme.Padding)
            Render();
        initialized = true;
    }

    private ResizeEdge ResizeEdgesAt(Point point)
    {
        double left = ShadowMargin, top = ShadowMargin;
        double right = ActualWidth - ShadowMargin, bottom = ActualHeight - ShadowMargin;
        if (point.X < left || point.Y < top || point.X > right || point.Y > bottom)
            return ResizeEdge.None;

        double gripBand = 25 * settings.Theme.Scale / 100.0;
        if (point.X >= right - gripBand && point.Y >= bottom - gripBand)
            return ResizeEdge.BottomRight;

        const double edgeBand = 7;
        var edges = ResizeEdge.None;
        if (point.X < left + edgeBand)
            edges |= ResizeEdge.Left;
        if (point.X > right - edgeBand)
            edges |= ResizeEdge.Right;
        if (point.Y < top + edgeBand)
            edges |= ResizeEdge.Top;
        if (point.Y > bottom - edgeBand)
            edges |= ResizeEdge.Bottom;
        return edges;
    }

    public bool TryGetWindowDrag(object? origin, Point point, out ResizeEdge edges)
    {
        edges = ResizeEdge.None;
        if (IsLocked)
            return false;
        bool inTitleBar = false;
        var element = origin as DependencyObject;
        while (element is not null)
        {
            if (element is ButtonBase or TextBoxBase or RangeBase or Thumb or ComboBox or DatePicker)
                return false;
            if (element == titleBand)
                inTitleBar = true;
            if (element == card)
            {
                edges = ResizeEdgesAt(point);
                return edges != ResizeEdge.None || inTitleBar;
            }
            element = InputParent(element);
        }
        return false;
    }

    private static DependencyObject? InputParent(DependencyObject element) => element switch
    {
        Visual visual => VisualTreeHelper.GetParent(visual),
        FrameworkContentElement content => content.Parent,
        _ => null
    };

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
            Render();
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
            Render();
    }

    public void RefreshTime()
    {
        DateTime now = DateTime.Now;
        if (now.Date != lastRender.Date || now < lastRender ||
            nextTimedDeadline is { } deadline && now >= deadline)
            deferredRowRefresh = true;
        RefreshDeferredRows();
    }

    public void ShowNotice(string? message)
    {
        if (message is null)
        {
            if (notice.Visibility == Visibility.Visible)
                Ui.FadeOutAndCollapse(notice);
            return;
        }
        bool wasHidden = notice.Visibility != Visibility.Visible;
        notice.Text = message;
        notice.Visibility = Visibility.Visible;
        if (wasHidden)
            Ui.Fade(notice, 0, 1, 160);
    }

    public void ClearNotice(string message)
    {
        if (notice.Text == message)
            ShowNotice(null);
    }

    private void Render()
    {
        var oldFocus = Keyboard.FocusedElement as CheckBox;
        var oldRows = oldFocus is null ? [] : taskRows.ToArray();
        int focusedIndex = Array.FindIndex(oldRows, row => ReferenceEquals(row.Value.Check, oldFocus));
        deferredRowRefresh = false;
        lastRender = DateTime.Now;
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
        ClearTaskDrag();
        SetAttachmentHover(null);
        Ui.DismissToolTip(taskScroll);
        taskRows.Clear();
        rowOrder.Clear();
        pending.Children.Clear();
        completed.Children.Clear();
        RefreshTaskNavigation();

        string query = SearchQuery;
        string view = ActiveView;
        if (view == TodoViews.Trash && query.Length == 0)
        {
            RenderTrash();
            UpdateExpandAllButton();
            if (focusedIndex >= 0)
                viewButton.Focus();
            return;
        }
        var visible = VisibleTasks();
        var remaining = visible.Where(item => !item.Done).ToArray();
        var finished = visible.Where(item => item.Done).ToArray();
        bool showFinished = settings.ShowCompleted || (query.Length > 0) || view == TodoViews.Completed;

        taskCount.Text = query.Length > 0 || view == TodoViews.Completed ? $"{visible.Length} 项" : $"{remaining.Length} 项";
        taskCount.Visibility = Visibility.Visible;
        if (visible.Length == 0)
        {
            var empty = Ui.Text(query.Length == 0 ? "这里还没有任务" : "没有找到匹配的任务", 14, "MutedBrush");
            empty.Margin = new Thickness(6, 12, 6, 10);
            pending.Children.Add(empty);
        }
        foreach (var item in remaining)
            pending.Children.Add(MakeRow(item));

        completedButton.Visibility = finished.Length == 0 || query.Length > 0 || view == TodoViews.Completed
            ? Visibility.Collapsed : Visibility.Visible;
        completedButton.Content = (settings.ShowCompleted ? "⌄" : "›") + "  已完成 " + finished.Length;
        AutomationProperties.SetName(completedButton, (settings.ShowCompleted ? "折叠" : "展开") + "已完成 " + finished.Length);
        if (showFinished)
        {
            // 展开“已完成”时只铺最近 200 条，避免几千条归档任务拖慢每次刷新。
            var recent = query.Length > 0 || view == TodoViews.Completed || finished.Length <= CompletedRowLimit
                ? finished
                : finished[^CompletedRowLimit..];
            foreach (var item in recent)
                completed.Children.Add(MakeRow(item));
            if (recent.Length < finished.Length)
            {
                var hint = Ui.Text("仅显示最近 " + CompletedRowLimit + " 条已完成，共 " + finished.Length + " 条。", 11, "MutedBrush");
                hint.Margin = new Thickness(6, 2, 6, 6);
                completed.Children.Add(hint);
            }
        }
        UpdateExpandAllButton();
        if (focusedIndex >= 0)
            RestoreTaskCheckFocus(oldRows[focusedIndex].Key, focusedIndex);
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

    private FrameworkElement MakeRow(TodoItem item)
    {
        var grid = new Grid { MinHeight = 30, Margin = new Thickness(0, settings.Theme.Padding, 0, settings.Theme.Padding) };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

        var handle = CanReorder ? CreateTaskHandle(item) : null;
        if (handle is not null)
            grid.Children.Add(handle);
        var check = new CheckBox { Style = rowStyles!.Value.Check,
            IsChecked = selecting ? selected.Contains(item) : item.Done };
        AutomationProperties.SetName(check, (selecting ? "选择 " : item.Done ? "取消完成 " : "完成 ") + item.Title);
        check.Checked += (_, _) => SetRowSelectionOrDone(item, true);
        check.Unchecked += (_, _) => SetRowSelectionOrDone(item, false);
        check.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is Key.Up or Key.Down)
            {
                args.Handled = true;
                MoveRowFocus(item, args.Key == Key.Up ? -1 : 1);
            }
            else if (args.Key == Key.Delete && !selecting)
            {
                args.Handled = true;
                DeleteRequested?.Invoke(item);
            }
        };
        Grid.SetColumn(check, 1);
        grid.Children.Add(check);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var heading = new DetailHeading(item) { Padding = new Thickness(4, 0, 2, 0), Child = text };
        Grid.SetColumn(heading, 2);
        grid.Children.Add(heading);
        var title = Ui.Text(item.Title, settings.Theme.Size, item.Done ? "MutedBrush" : "InkBrush");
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
            var time = Ui.Text(overdue ? "逾期 · " + date : date, Math.Max(12, settings.Theme.Size - 3),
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
            var extra = Ui.Text(metadata, Math.Max(11, settings.Theme.Size - 4), "MutedBrush");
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

        var feedback = new Border { CornerRadius = new CornerRadius(5), Opacity = 0, IsHitTestVisible = false };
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
        var row = new Border { Child = rowContent, Style = rowStyles!.Value.Row };
        row.SetResourceReference(BorderBrushProperty, "LineBrush");
        if (!selecting)
        {
            row.ContextMenu = CreateMenu();
            row.ContextMenu.MaxWidth = 276;
            row.ContextMenuOpening += (_, _) => PopulateItemMenu(row.ContextMenu, item);
        }
        EnableAttachmentDrop(row, item, attachmentTarget);
        taskRows.Add(item, new TaskRow(row, handle, feedback, check));
        rowOrder.Add(item);
        if (SearchQuery.Length == 0 && item.Details.Id is { } id && enteringRows.Remove(id))
        {
            row.Opacity = 0;
            row.Loaded += (_, _) => Ui.SlideFadeIn(row);
        }
        return row;
    }

    // 复选框上的上下键在行之间移动，Delete 把当前任务移到回收站。
    private void MoveRowFocus(TodoItem item, int delta)
    {
        int index = rowOrder.IndexOf(item);
        if (index < 0)
            return;
        int next = index + delta;
        if (next < 0 || next >= rowOrder.Count)
            return;
        if (taskRows.TryGetValue(rowOrder[next], out var row))
            row.Check.Focus();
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
                    field.Children.Add(SelectableInfoText(item, "补充信息名称", entry.Name, 11, "MutedBrush"));
                    var value = SelectableInfoText(item, "补充信息内容：" + entry.Name,
                        entry.Value, Math.Max(12, settings.Theme.Size - 1), "InkBrush");
                    value.Margin = new Thickness(0, 1, 0, 0);
                    field.Children.Add(value);
                    content.Children.Add(field);
                }
                if (files.Length + links.Length > 0)
                    AddInlineAttachments(content, files, links);
                if (content.Children.Count == 0)
                    content.Children.Add(Ui.Text("暂无补充信息或附件", 12, "MutedBrush"));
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
