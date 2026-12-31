using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace HanLin.ToDo;

internal sealed partial class DesktopSurface : IDisposable
{
    private static readonly Dictionary<IntPtr, DesktopSurface> visibleSurfaces = new();
    private readonly DesktopNoteView view;
    private readonly DesktopResizeViewport viewport;
    private readonly Func<IReadOnlyList<PlacementUpdate>, bool> savePlacements;
    private readonly Func<IntPtr, bool>? displayChangePending;
    private string caption;
    private readonly DispatcherTimer dragTimer;
    private NotePreferences preferences;
    private HwndSource? source;
    private Point? position;
    private Point dragStart;
    private Point lastDragCursor;
    private DispatcherOperation? pendingDragUpdate;
    private Point? pendingDragPosition;
    private Native.Rect originalBounds;
    private Native.Rect moveBounds;
    private Forms.Screen? moveScreen;
    private Rectangle moveWorkArea;
    private readonly List<DesktopSnap.Target> snapTargets = new();
    private readonly List<(IntPtr Handle, Rectangle Card, ResizeEdge Edges)> movingGuidePanes = new();
    private readonly List<DesktopDock.SizeGuide> dockSizeGuides = new();
    private readonly Dictionary<IntPtr, (DesktopSnap.SizeMatch Width, DesktopSnap.SizeMatch Height)> sizeHints = new();
    private DesktopSnap.Guide? horizontalGuide;
    private DesktopSnap.Guide? verticalGuide;
    private IntPtr registeredHandle;
    private ResizeEdge resizeEdges;
    private bool topMost;
    private int pendingZOrder;
    private bool dragging;
    private bool movedPastThreshold;
    private bool disposed;

    public event Action? CloseRequested;
    public NotePlacement? DisplayPlacement { get; private set; }
    public bool VisibilityRequested { get; private set; }

    public DesktopSurface(DesktopNoteView view, NotePreferences preferences, Func<IReadOnlyList<PlacementUpdate>, bool> savePlacements,
        Guid? textNoteId = null,
        string caption = "HanLin-ToDo Desktop", Func<IntPtr, bool>? displayChangePending = null)
    {
        this.view = view;
        viewport = new DesktopResizeViewport { Child = view };
        this.preferences = preferences;
        this.savePlacements = savePlacements;
        this.displayChangePending = displayChangePending;
        TextNoteId = textNoteId;
        this.caption = caption;
        Apply(preferences);

        dragTimer = new DispatcherTimer(DispatcherPriority.Input, view.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        dragTimer.Tick += (_, _) =>
        {
            if (IsSweeping)
            {
                if (!view.IsMouseCaptured || !Native.PrimaryButtonDown() || !Native.DockModifierDown())
                    FinishPointerGesture();
                else
                    SampleDockSelection();
                return;
            }
            if (dragging && Native.EscapeDown())
            {
                EndDrag(cancel: true);
                return;
            }
            if (!dragging)
                return;
            if (!view.IsMouseCaptured || !Native.PrimaryButtonDown())
                FinishPointerGesture();
            else
                QueueDragUpdate();
        };
        view.LostMouseCapture += (_, _) =>
        {
            if (!view.IsMouseCaptured)
                FinishPointerGesture();
        };
        view.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(DismissOtherDockSelection), handledEventsToo: true);
        view.PreviewMouseLeftButtonDown += BeginDrag;
        view.PreviewMouseMove += (_, args) =>
        {
            if (IsSweeping)
                SampleDockSelection(Native.MouseMessagePosition(args.Timestamp));
            else if (dragging && Native.PrimaryButtonDown())
                QueueDragUpdate();
        };
        view.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (IsSweeping || dragging)
                args.Handled = true;
            FinishPointerGesture(Native.MouseMessagePosition(args.Timestamp));
        };
        view.QueryCursor += SetWindowCursor;
        view.PreviewKeyDown += HandleWindowKey;
        view.PreviewKeyUp += (_, args) => UpdateCursorForShift(args);
    }

    public void Apply(NotePreferences next)
    {
        bool dockChanged = next.Locked != preferences.Locked || next.Theme != preferences.Theme;
        preferences = next;
        position = next.Left is int left && next.Top is int top ? new Point(left, top) : null;
        if (committingPlacement && position is not null)
            DisplayPlacement = NotePlacement.From(next);
        else if (!dragging && !IsLinkedDragMember && displayChangePending?.Invoke(source?.Handle ?? IntPtr.Zero) != true)
            PositionWindow(position);
        if (dockChanged && registeredHandle != IntPtr.Zero)
            QueueDockRefresh();
        if (next.Pinned != topMost)
        {
            topMost = next.Pinned;
            ApplyTopMost();
        }
    }

    // 置顶用 SetWindowPos 切换，窗口的 WindowPosChanging 钩子会放行这两个请求。
    private void ApplyTopMost()
    {
        if (source is not { IsDisposed: false } host)
            return;
        // Windows 在 WM_WINDOWPOSCHANGING 里把 HWND_TOPMOST 解析成具体层叠位置，
        // 钩子无法凭 InsertAfter 分辨显式请求，所以用这个标记放行并改写目标层。
        pendingZOrder = topMost ? 1 : 2;
        try
        {
            Native.SetWindowPos(host.Handle, topMost ? Native.TopMostWindow : Native.NotTopMostWindow,
                0, 0, 0, 0, Native.NoMove | Native.NoSize | Native.NoActivate);
        }
        finally
        {
            pendingZOrder = 0;
        }
    }

    public void SetVisible(bool visible)
    {
        if (disposed)
            return;
        VisibilityRequested = visible;
        if (!visible)
            FinishBeforeHiding();

        if (visible)
        {
            IntPtr owner = Native.DesktopHost();
            if (owner == IntPtr.Zero)
                return;
            if (source is not { IsDisposed: false } active || Native.GetWindow(active.Handle, Native.OwnerWindow) != owner)
            {
                ResetHost();
                BuildHost(owner);
            }
        }

        if (source is { IsDisposed: false } host && Native.IsWindowVisible(host.Handle) != visible)
        {
            if (visible)
                PositionWindow(position);
            Native.SetWindowPos(host.Handle, Native.BottomWindow, 0, 0, 0, 0,
                Native.NoMove | Native.NoSize | Native.NoActivate
                | (visible ? Native.ShowWindow : Native.HideWindow | Native.NoZOrder));
        }
        if (visible && source is { IsDisposed: false } surface && Native.IsWindowVisible(surface.Handle))
        {
            bool newlyVisible = registeredHandle != surface.Handle;
            registeredHandle = surface.Handle;
            visibleSurfaces[registeredHandle] = this;
            QueueDockRefresh(alignSeams: newlyVisible);
            if (topMost)
                ApplyTopMost();
        }
        else
        {
            if (viewportSlot is not null && source is { IsDisposed: false } hidden &&
                !Native.IsWindowVisible(hidden.Handle) && Native.GetWindowRect(hidden.Handle, out var bounds))
                PlaceDisplayedWindow(hidden.Handle, bounds, DisplayedBounds(bounds), compact: true);
            UnregisterSnapTarget();
        }
    }

    public void Activate()
    {
        if (source is { IsDisposed: false } host)
        {
            if (topMost)
                ApplyTopMost();
            Native.SetForegroundWindow(host.Handle);
        }
    }

    public void SetCaption(string text)
    {
        caption = text;
        if (source is { IsDisposed: false } host)
            Native.SetWindowText(host.Handle, caption);
    }

    private void UpdateCursorForShift(KeyEventArgs args)
    {
        if (!dragging && !args.IsRepeat && args.Key is Key.LeftShift or Key.RightShift)
            Mouse.UpdateCursor();
    }

    public void EndDrag(bool cancel = false)
    {
        if (!dragging)
        {
            if (activeWindowDrag is { } owner && owner != this && IsLinkedDragMember)
                owner.EndDrag(cancel);
            return;
        }
        dragging = false;
        pendingDragUpdate?.Abort();
        pendingDragUpdate = null;
        pendingDragPosition = null;
        dragTimer.Stop();
        ResetSnapGuides();
        dragMoves.Clear();
        // Keep the composed viewport in place. Saving uses the slot's bounds, and
        // cancellation restores that same slot through the placement history path.
        resizeViewports = null;
        if (!cancel && movedPastThreshold)
        {
            // Include the final one-pixel correction in the same placement and undo step.
            var moved = placementAtDragStart.Where(before => before.Surface.TryReadPlacement(out var after) &&
                !before.Matches(after)).Select(before => before.Surface.registeredHandle).ToHashSet();
            if (moved.Count != 0)
                AlignDockSeams(moved.Contains);
        }
        resizeEdges = ResizeEdge.None;
        dockResize = null;
        movingDock = null;
        dockDragPreview = false;
        activeWindowDrag = null;
        if (view.IsMouseCaptured)
            view.ReleaseMouseCapture();

        FinishPlacementDrag(cancel);
        if (movedPastThreshold || dockAlignmentQueued)
        {
            QueueDockRefresh();
            FlushDockRefresh();
        }
    }

    private static bool EqualBounds(Native.Rect a, Native.Rect b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private void BuildHost(IntPtr owner)
    {
        // Explorer owns the note, so Windows keeps it above the desktop as a single group.
        // WS_OVERLAPPED preserves a top-level input HWND without exposing the owner via GetParent.
        var parameters = new HwndSourceParameters(caption,
            NoteTheme.DefaultWidth + 2 * DesktopNoteView.ShadowMargin,
            NoteTheme.DefaultHeight + 2 * DesktopNoteView.ShadowMargin)
        {
            ParentWindow = owner,
            WindowStyle = Native.Overlapped,
            ExtendedWindowStyle = Native.ToolWindow,
            UsesPerPixelTransparency = true,
            HwndSourceHook = NoteMessage
        };
        source = new HwndSource(parameters) { SizeToContent = SizeToContent.Manual };
        if (Native.GetWindow(source.Handle, Native.OwnerWindow) != owner)
        {
            ResetHost();
            return;
        }
        source.DpiChanged += (_, _) => view.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (displayChangePending?.Invoke(source?.Handle ?? IntPtr.Zero) == true)
                return;
            if (!dragging && !IsLinkedDragMember)
                PositionWindow(position);
            else if (source is { IsDisposed: false } host &&
                Native.GetWindowRect(host.Handle, out var bounds))
            {
                var displayed = DisplayedBounds(bounds);
                SetViewportBounds(displayed, bounds, WindowScale(host.Handle));
                if (resizeEdges == ResizeEdge.None)
                    moveBounds = displayed;
            }
            if (registeredHandle != IntPtr.Zero)
                QueueDockRefresh();
        }));
        source.RootVisual = viewport;
        // Explorer 重建桌面会新建宿主窗口，置顶状态要重新应用。
        ApplyTopMost();
    }

    private void PositionWindow(Point? target, Forms.Screen? screen = null)
    {
        if (disposed || source is null || source.IsDisposed || !Native.GetWindowRect(source.Handle, out var rect))
            return;

        screen ??= target is { } location ? Forms.Screen.FromPoint(location) : Forms.Screen.PrimaryScreen;
        var area = screen?.WorkingArea ?? Forms.SystemInformation.WorkingArea;
        IntPtr window = source.Handle;
        NoteTheme theme = preferences.Theme;
        double scale = WindowScale(window);
        var displayed = DisplayedBounds(rect);
        bool crossing = viewportSlot is not null && screen is not null &&
            Forms.Screen.FromRectangle(Rectangle.FromLTRB(displayed.Left, displayed.Top, displayed.Right, displayed.Bottom))
                .DeviceName != screen.DeviceName;
        bool hidden = !Native.IsWindowVisible(window);
        var content = BoundsInWorkArea(theme, target, area, scale, preferences.Pixels);
        PlaceDisplayedWindow(window, rect, content, compact: crossing,
            reservedHost: hidden ? ReserveLayerSpace(content, area, scale) : null);

        // Crossing to another display can change the HWND DPI during the first move.
        double newScale = WindowScale(window);
        if (newScale != scale && Native.GetWindowRect(window, out var moved))
        {
            content = BoundsInWorkArea(theme, target, area, newScale, preferences.Pixels);
            PlaceDisplayedWindow(window, moved, content, compact: true,
                reservedHost: hidden ? ReserveLayerSpace(content, area, newScale) : null);
        }
        if (TryGetDisplayedBounds(out var final))
            DisplayPlacement = NotePlacement.FromBounds(
                Rectangle.FromLTRB(final.Left, final.Top, final.Right, final.Bottom),
                (int)Math.Round(96 * WindowScale(window)), theme.Scale);
    }

    private static Native.Rect BoundsInWorkArea(NoteTheme theme, Point? target, Rectangle area, double scale,
        NotePixels? pixels)
    {
        int width = ToPixels(theme.Width, scale);
        int height = ToPixels(theme.Height, scale);
        if (pixels is not null && pixels.Dpi == (int)Math.Round(scale * 96))
        {
            if (pixels.Width > 0 && ToCardUnits(pixels.Width, scale) == theme.Width)
                width = pixels.Width;
            if (pixels.Height > 0 && ToCardUnits(pixels.Height, scale) == theme.Height)
                height = pixels.Height;
        }
        var workArea = area;
        area = FrameArea(workArea, scale);
        width = Math.Min(width, area.Width);
        height = Math.Min(height, area.Height);
        var point = target ?? new Point(workArea.Right - width - 18, workArea.Top + 20);
        int x = Math.Clamp(point.X, area.Left, Math.Max(area.Left, area.Right - width));
        int y = Math.Clamp(point.Y, area.Top, Math.Max(area.Top, area.Bottom - height));
        return new Native.Rect(x, y, x + width, y + height);
    }

    private static bool PlaceWindow(IntPtr window, Native.Rect current, Native.Rect target) =>
        EqualBounds(current, target) || Native.SetWindowPos(window, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height,
            PlacementFlags(current, target));

    private static uint PlacementFlags(Native.Rect current, Native.Rect target) =>
        Native.NoActivate | Native.NoZOrder |
        (target.Left == current.Left && target.Top == current.Top ? Native.NoMove : 0U) |
        (current.Width == target.Width && current.Height == target.Height ? Native.NoSize : 0U);

    private IntPtr NoteMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == Native.CloseMessage && !disposed)
        {
            // Only individual notes have a close action. Destroying just the
            // main HWND would leave a running tray app with a missing task list.
            if (CloseRequested is { } close)
                view.Dispatcher.BeginInvoke(close);
            handled = true;
            return IntPtr.Zero;
        }
        if (message == Native.NcCalcSize)
        {
            // The WPF card supplies its own title bar and resize handles.
            handled = true;
            return IntPtr.Zero;
        }
        if (message == Native.WindowPosChanging)
        {
            var change = Marshal.PtrToStructure<Native.WindowPos>(lParam);
            bool visibilityFiltered = !disposed && source is { IsDisposed: false } host && host.Handle == window
                && change.ConstrainVisibility(VisibilityRequested);
            bool reorder = (change.Flags & Native.NoZOrder) == 0;
            if (reorder)
            {
                if (pendingZOrder != 0)
                {
                    change.InsertAfter = pendingZOrder == 1 ? Native.TopMostWindow : Native.NotTopMostWindow;
                    change.Flags &= ~Native.NoZOrder;
                }
                else if (topMost)
                {
                    // 置顶期间忽略普通层叠请求，窗口保持在上层，不会被点回桌面层。
                    change.Flags |= Native.NoZOrder;
                }
                else if (!topMost)
                {
                    // Let focus change in place. For stacking requests, Windows clamps HWND_BOTTOM
                    // just above the owner, including when Explorer restores ordinary windows.
                    change.Flags |= Native.NoOwnerZOrder;
                    if ((change.Flags & Native.NoActivate) == 0)
                        change.Flags |= Native.NoZOrder;
                    else
                        change.InsertAfter = Native.BottomWindow;
                }
            }
            if (visibilityFiltered || reorder)
                Marshal.StructureToPtr(change, lParam, false);
        }
        if (message == Native.WindowPosChanged && registeredHandle != IntPtr.Zero)
        {
            var changed = Marshal.PtrToStructure<Native.WindowPos>(lParam);
            bool movedOrResized = (changed.Flags & (Native.NoMove | Native.NoSize)) != (Native.NoMove | Native.NoSize);
            bool translating = (changed.Flags & Native.NoSize) != 0 &&
                activeWindowDrag is { movedPastThreshold: true, resizeEdges: ResizeEdge.None } drag &&
                (drag == this || IsLinkedDragMember);
            if (movedOrResized && !translating)
                QueueDockRefresh();
        }
        if (message == Native.MouseActivate)
        {
            handled = true;
            return new IntPtr(Native.ActivateAndDeliver);
        }
        if (Native.HandleMinimize(window, message, wParam))
        {
            handled = true;
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    private void BeginDrag(object sender, MouseButtonEventArgs args)
    {
        if (activeWindowDrag is not null || sweepOwner is not null || source is not { IsDisposed: false } host
            || !Native.GetCursorPos(out var cursor))
            return;

        FlushDockRefresh();
        if (!TryGetDisplayedBounds(out var window))
            return;
        var screenPoint = Native.MouseMessagePosition(args.Timestamp) ?? new Point(cursor.X, cursor.Y);
        var hit = view.PointFromScreen(new System.Windows.Point(screenPoint.X, screenPoint.Y));
        var edges = view.ResizeEdgesAt(hit);
        bool shiftHeld = Native.DockModifierDown();
        if (shiftHeld && edges == ResizeEdge.None)
        {
            if (view.IsEditingText(args.OriginalSource)) return;
            args.Handled = BeginDockSelection(screenPoint);
            return;
        }
        if (preferences.Locked)
        {
            args.Handled = shiftHeld;
            return;
        }

        DesktopDock.Resize? linked = ResizePlan(host.Handle, edges, resizeTogether: shiftHeld);
        if (linked is not null)
        {
            edges = linked.Edges;
            if (edges == ResizeEdge.None)
            {
                args.Handled = true;
                return;
            }
        }
        else if (!shiftHeld && !view.TryGetWindowDrag(args.OriginalSource, hit, out edges))
        {
            return;
        }
        var moving = edges == ResizeEdge.None && dockSelection.Contains(host.Handle) ? selectedDock : null;
        if (moving?.Panes.Any(pane => pane.Locked) == true)
        {
            ShowPlacementNotice("请先解锁组合中的窗口。");
            args.Handled = true;
            return;
        }

        var placement = CaptureDragPlacement(linked?.Group ?? moving);
        if (placement.Length == 0 || !view.CaptureMouse())
            return;
        placementAtDragStart = placement;
        dockResize = linked;
        movingDock = moving;
        activeWindowDrag = this;
        resizeEdges = edges;
        originalBounds = moveBounds = window;
        dragStart = lastDragCursor = screenPoint;
        movedPastThreshold = false;
        dragging = true;
        view.FocusChrome();
        if (edges == ResizeEdge.None)
        {
            moveScreen = Forms.Screen.FromPoint(dragStart);
            moveWorkArea = moveScreen.WorkingArea;
        }
        dragTimer.Start();
        args.Handled = true;
    }

    private void QueueDragUpdate()
    {
        if (!Native.GetCursorPos(out var cursor))
            return;
        var point = new Point(cursor.X, cursor.Y);
        if (pendingDragUpdate is null && point == lastDragCursor)
            return;
        pendingDragPosition = point;
        pendingDragUpdate ??= view.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(ApplyDragUpdate));
    }

    private void ApplyDragUpdate()
    {
        pendingDragUpdate = null;
        if (!dragging || !view.IsMouseCaptured || !Native.PrimaryButtonDown() || pendingDragPosition is not { } point)
            return;
        pendingDragPosition = null;
        MoveFromPoint(point);
        // Paint the joins for these bounds in the same frame as the resize.
        FlushDockRefresh();
    }

    private void MoveFromPoint(Point point, bool finalPosition = false)
    {
        if (point == lastDragCursor)
            return;
        lastDragCursor = point;
        int dx = point.X - dragStart.X;
        int dy = point.Y - dragStart.Y;
        if (!movedPastThreshold)
        {
            var dpi = VisualTreeHelper.GetDpi(view);
            movedPastThreshold = Math.Abs(dx) >= SystemParameters.MinimumHorizontalDragDistance * dpi.DpiScaleX
                || Math.Abs(dy) >= SystemParameters.MinimumVerticalDragDistance * dpi.DpiScaleY;
            if (!movedPastThreshold)
                return;
        }
        if (dockResize is { } linked)
            ResizeDock(linked, dx, dy, finalPosition);
        else if (movingDock is { } group)
            MoveDock(group, dx, dy);
        else if (resizeEdges == ResizeEdge.None)
            MoveWindow(new Point(originalBounds.Left + dx, originalBounds.Top + dy), point);
        else
            ResizeWindow(dx, dy);
    }

    private void MoveWindow(Point target, Point cursor)
    {
        if (source is not { IsDisposed: false } host || moveScreen is null)
            return;
        if (!moveScreen.Bounds.Contains(cursor))
        {
            var next = Forms.Screen.FromPoint(cursor);
            if (!moveScreen.Equals(next))
            {
                moveScreen = next;
                moveWorkArea = next.WorkingArea;
                ResetSnapGuides();
                PositionWindow(target, next);
                if (!TryGetDisplayedBounds(out var placed))
                    return;
                moveBounds = placed;
            }
        }

        // A move on the same display only changes the top-left of the existing WPF surface.
        int width = moveBounds.Width;
        int height = moveBounds.Height;
        double scale = WindowScale(host.Handle);
        var area = FrameArea(moveWorkArea, scale);
        int x = Math.Clamp(target.X, area.Left, Math.Max(area.Left, area.Right - width));
        int y = Math.Clamp(target.Y, area.Top, Math.Max(area.Top, area.Bottom - height));
        var nextBounds = SnapBounds(host.Handle, new Native.Rect(x, y, x + width, y + height), area, scale);
        if (!EqualBounds(nextBounds, moveBounds) && Native.GetWindowRect(host.Handle, out var frame) &&
            PlaceDisplayedWindow(host.Handle, frame, nextBounds))
            moveBounds = nextBounds;
        UpdateDockDragPreview(!EqualBounds(moveBounds, originalBounds));
    }

    private void ResizeWindow(int dx, int dy)
    {
        if (source is not { IsDisposed: false } || !Native.GetWindowRect(source.Handle, out var current))
            return;

        var target = originalBounds;
        var center = new Point(target.Left + target.Width / 2, target.Top + target.Height / 2);
        double scale = WindowScale(source.Handle);
        var area = FrameArea(Forms.Screen.FromPoint(center).WorkingArea, scale);
        int minWidth = Math.Min(target.Width, ToPixels(preferences.Theme.MinimumWidth, scale));
        int minHeight = Math.Min(target.Height, ToPixels(preferences.Theme.MinimumHeight, scale));
        int maxSize = ToPixels(NoteTheme.MaximumDimension, scale);
        if ((resizeEdges & ResizeEdge.Left) != 0)
            target.Left = Math.Clamp(target.Left + dx, Math.Max(area.Left, target.Right - maxSize),
                Math.Max(area.Left, target.Right - minWidth));
        if ((resizeEdges & ResizeEdge.Right) != 0)
            target.Right = Math.Clamp(target.Right + dx, target.Left + minWidth,
                Math.Max(target.Left + minWidth, Math.Min(area.Right, target.Left + maxSize)));
        if ((resizeEdges & ResizeEdge.Top) != 0)
            target.Top = Math.Clamp(target.Top + dy, Math.Max(area.Top, target.Bottom - maxSize),
                Math.Max(area.Top, target.Bottom - minHeight));
        if ((resizeEdges & ResizeEdge.Bottom) != 0)
            target.Bottom = Math.Clamp(target.Bottom + dy, target.Top + minHeight,
                Math.Max(target.Top + minHeight, Math.Min(area.Bottom, target.Top + maxSize)));
        target = SnapBounds(source.Handle, target, area, scale, minWidth, minHeight, maxSize);
        if (PlaceDisplayedWindow(source.Handle, current, target))
            UpdateDockDragPreview(!EqualBounds(target, originalBounds));
    }

    private Native.Rect SnapBounds(IntPtr window, Native.Rect target, Rectangle area, double scale,
        int minWidth = 0, int minHeight = 0, int maxSize = 0)
    {
        snapTargets.Clear();
        foreach (var (handle, surface) in visibleSurfaces)
        {
            if (handle == window || movingDock?.Panes.Any(pane => pane.Handle == handle) == true ||
                !Native.IsWindowVisible(handle) || !surface.TryGetDisplayedBounds(out var bounds))
                continue;
            var card = CardBounds(bounds, ShadowPixels(WindowScale(handle)));
            if (card.Width > 0 && card.Height > 0)
                snapTargets.Add(new DesktopSnap.Target(handle, card));
        }

        int shadow = ShadowPixels(scale);
        var visibleCard = CardBounds(target, shadow);
        var cardArea = Rectangle.Inflate(area, -shadow, -shadow);
        snapTargets.Add(new DesktopSnap.Target(IntPtr.Zero, cardArea));
        int threshold = DesktopSnap.SnapDistance(scale);
        var horizontal = DesktopSnap.Find(visibleCard, cardArea, resizeEdges, horizontal: true,
            minWidth - 2 * shadow, maxSize - 2 * shadow, threshold, horizontalGuide, snapTargets);
        var vertical = DesktopSnap.Find(visibleCard, cardArea, resizeEdges, horizontal: false,
            minHeight - 2 * shadow, maxSize - 2 * shadow, threshold, verticalGuide, snapTargets);
        int dx = horizontal?.Offset ?? 0;
        int dy = vertical?.Offset ?? 0;
        bool move = resizeEdges == ResizeEdge.None;
        if (move || (resizeEdges & ResizeEdge.Left) != 0)
            target.Left += dx;
        if (move || (resizeEdges & ResizeEdge.Right) != 0)
            target.Right += dx;
        if (move || (resizeEdges & ResizeEdge.Top) != 0)
            target.Top += dy;
        if (move || (resizeEdges & ResizeEdge.Bottom) != 0)
            target.Bottom += dy;
        var guideEdges = (horizontal?.Guide.MovingEdges ?? ResizeEdge.None)
            | (vertical?.Guide.MovingEdges ?? ResizeEdge.None);
        if (horizontal is not null)
            guideEdges |= move ? ResizeEdge.Left | ResizeEdge.Right : resizeEdges & (ResizeEdge.Left | ResizeEdge.Right);
        if (vertical is not null)
            guideEdges |= move ? ResizeEdge.Top | ResizeEdge.Bottom : resizeEdges & (ResizeEdge.Top | ResizeEdge.Bottom);
        var snapped = CardBounds(target, shadow);
        movingGuidePanes.Clear();
        if (movingDock is { } group)
        {
            int groupX = snapped.Left - group.Bounds.Left;
            int groupY = snapped.Top - group.Bounds.Top;
            foreach (var pane in group.Panes)
            {
                var card = pane.Card;
                card.Offset(groupX, groupY);
                movingGuidePanes.Add((pane.Handle, card, guideEdges));
            }
        }
        else
        {
            movingGuidePanes.Add((window, snapped, guideEdges));
        }
        ShowAlignmentGuides(horizontal?.Guide, vertical?.Guide, sizeSnapDistance: move ? 0 : threshold);
        return target;
    }

    private void ShowAlignmentGuides(DesktopSnap.Guide? horizontal, DesktopSnap.Guide? vertical,
        DesktopDock.Resize? linked = null, Rectangle[]? cards = null, int sizeSnapDistance = 0)
    {
        horizontalGuide = horizontal;
        verticalGuide = vertical;
        nextGuides.Clear();
        sizeHints.Clear();
        foreach (var (handle, card, edges) in movingGuidePanes)
        {
            if (edges == ResizeEdge.None)
                continue;
            foreach (var target in snapTargets)
            {
                if (target.Handle == handle)
                    continue;
                var (local, remote) = DesktopSnap.AlignedEdges(card, edges, target.Card);
                Mark(handle, local);
                if (target.Handle == IntPtr.Zero)
                    continue;
                Mark(target.Handle, remote);
                if (sizeSnapDistance > 0 && DesktopSnap.IsWithinSizeRange(card, target.Card, sizeSnapDistance))
                {
                    MarkSizeMatch(handle, target.Handle, edges, ResizeEdge.Left | ResizeEdge.Right,
                        card.Width, target.Card.Width);
                    MarkSizeMatch(handle, target.Handle, edges, ResizeEdge.Top | ResizeEdge.Bottom,
                        card.Height, target.Card.Height);
                }
            }
        }
        MarkSnap(horizontal);
        MarkSnap(vertical);
        if (linked is not null && cards is not null)
        {
            dockSizeGuides.Clear();
            linked.AddSizeGuides(dockSizeGuides);
            Rectangle? groupBounds = null;
            foreach (var size in dockSizeGuides)
            {
                if (!visibleSurfaces.ContainsKey(size.Reference))
                    continue;
                Mark(size.Reference, size.Edges);
                if (size.Moving is { } pane)
                {
                    Mark(pane, size.Edges);
                }
                else
                {
                    groupBounds ??= cards.Aggregate(Rectangle.Union);
                    for (int i = 0; i < cards.Length; i++)
                        Mark(linked.Group.Panes[i].Handle, OuterEdges(cards[i], groupBounds.Value) & size.Edges);
                }
                MarkSize(size.Moving ?? registeredHandle, size.Edges, size.Size);
            }
        }

        foreach (var handle in shownGuides.Keys)
            if (!nextGuides.ContainsKey(handle) && visibleSurfaces.TryGetValue(handle, out var noLongerAligned))
                noLongerAligned.view.ShowSnapGuide(ResizeEdge.None);
        foreach (var (handle, edges) in nextGuides)
        {
            if (!visibleSurfaces.TryGetValue(handle, out var aligned))
                continue;
            var (width, height) = sizeHints.GetValueOrDefault(handle);
            // Keep each dimension's words and percentage together when the badge wraps.
            var widthLabel = Caption(width, "同\u2060宽", "宽\u2060度\u00A050%");
            var heightLabel = Caption(height, "同\u2060高", "高\u2060度\u00A050%");
            var label = widthLabel is null ? heightLabel : heightLabel is null ? widthLabel : widthLabel + " · " + heightLabel;
            aligned.view.ShowSnapGuide(edges, label);
        }
        (shownGuides, nextGuides) = (nextGuides, shownGuides);

        void MarkSnap(DesktopSnap.Guide? guide)
        {
            if (guide is not { } match)
                return;
            if (movingDock is null)
                Mark(registeredHandle, match.MovingEdges);
            if (match.Target != IntPtr.Zero)
                Mark(match.Target, match.ReferenceEdges);
            MarkSize(registeredHandle, match.MovingEdges, match.Size);
        }

        void MarkSize(IntPtr handle, ResizeEdge edges, DesktopSnap.SizeMatch match)
        {
            if (match == DesktopSnap.SizeMatch.None)
                return;
            var (width, height) = sizeHints.GetValueOrDefault(handle);
            if ((edges & (ResizeEdge.Left | ResizeEdge.Right)) != 0)
                width |= match;
            if ((edges & (ResizeEdge.Top | ResizeEdge.Bottom)) != 0)
                height |= match;
            sizeHints[handle] = (width, height);
        }

        void MarkSizeMatch(IntPtr handle, IntPtr reference, ResizeEdge activeEdges, ResizeEdge axis, int size, int referenceSize)
        {
            if ((activeEdges & axis) == 0)
                return;
            var match = DesktopSnap.MatchingSize(size, referenceSize);
            if (match == DesktopSnap.SizeMatch.None)
                return;
            Mark(handle, axis);
            Mark(reference, axis);
            MarkSize(handle, axis, match);
        }

        static string? Caption(DesktopSnap.SizeMatch match, string equal, string half) => match switch
        {
            DesktopSnap.SizeMatch.Equal => equal,
            DesktopSnap.SizeMatch.Half => half,
            DesktopSnap.SizeMatch.Equal | DesktopSnap.SizeMatch.Half => equal + "\u00A0·\u00A0" + half,
            _ => null
        };

        void Mark(IntPtr handle, ResizeEdge edges)
        {
            if (edges != ResizeEdge.None)
                nextGuides[handle] = nextGuides.GetValueOrDefault(handle) | edges;
        }
    }

    private void ResetSnapGuides()
    {
        horizontalGuide = verticalGuide = null;
        HideSnapGuides();
    }

    private void HideSnapGuides()
    {
        foreach (var handle in shownGuides.Keys)
            if (visibleSurfaces.TryGetValue(handle, out var surface))
                surface.view.ShowSnapGuide(ResizeEdge.None);
        shownGuides.Clear();
    }

    private void UnregisterSnapTarget()
    {
        if (registeredHandle == IntPtr.Zero)
            return;
        if (dockSelection.Contains(registeredHandle))
        {
            sweepOwner?.EndDockSelection(cancel: true);
            ClearDockSelection();
        }
        visibleSurfaces.Remove(registeredHandle);
        registeredHandle = IntPtr.Zero;
        view.ShowSnapGuide(ResizeEdge.None);
        view.ShowDockSelection(ResizeEdge.None);
        view.SetDockAppearance(null);
        QueueDockRefresh();
    }

    // Only the visible card must fit inside the monitor work area.
    internal static Rectangle FrameArea(Rectangle workArea, double scale)
    {
        int shadow = ShadowPixels(scale);
        return Rectangle.Inflate(workArea, shadow, shadow);
    }

    internal static int ShadowPixels(double scale) => (int)Math.Round(DesktopNoteView.ShadowMargin * scale);

    private static Rectangle CardBounds(Native.Rect bounds, int shadow) =>
        Rectangle.FromLTRB(bounds.Left + shadow, bounds.Top + shadow, bounds.Right - shadow, bounds.Bottom - shadow);

    private static double WindowScale(IntPtr window)
    {
        uint dpi = Native.GetDpiForWindow(window);
        return dpi > 0 ? dpi / 96.0 : 1;
    }

    internal static int ToPixels(int cardUnits, double scale) =>
        (int)Math.Round((cardUnits + 2 * DesktopNoteView.ShadowMargin) * scale);

    internal static int ToCardUnits(int pixels, double scale) =>
        (int)Math.Round(pixels / scale) - 2 * DesktopNoteView.ShadowMargin;

    private void ResetHost()
    {
        FinishBeforeHiding();
        UnregisterSnapTarget();
        if (source is { IsDisposed: false })
        {
            source.RootVisual = null;
            source.Dispose();
        }
        source = null;
        viewportSlot = null;
        viewport.SetSlot(null);
    }

    public void Dispose()
    {
        disposed = true;
        ResetHost();
        undoPlacements.RemoveAll(edit => edit.Changes.Any(change => change.Before.Surface == this));
        redoPlacements.RemoveAll(edit => edit.Changes.Any(change => change.Before.Surface == this));
    }
}

internal static partial class Native
{
    public const int Overlapped = 0;
    public const int Popup = unchecked((int)0x80000000);
    public const int ToolWindow = 0x00000080;
    public static readonly IntPtr BottomWindow = new(1);
    public static readonly IntPtr TopMostWindow = new(-1);
    public static readonly IntPtr NotTopMostWindow = new(-2);
    public const int OwnerWindow = 4;
    public const uint NoSize = 0x0001;
    public const uint NoMove = 0x0002;
    public const uint NoZOrder = 0x0004;
    public const uint NoActivate = 0x0010;
    public const uint ShowWindow = 0x0040;
    public const uint HideWindow = 0x0080;
    public const uint NoOwnerZOrder = 0x0200;
    public const int HotKeyMessage = 0x0312;
    public const int CloseMessage = 0x0010;
    public const int MouseActivate = 0x0021;
    public const int ActivateAndDeliver = 1;
    public const int WindowPosChanging = 0x0046;
    public const int WindowPosChanged = 0x0047;
    public const int NcCalcSize = 0x0083;
    public const int SysCommand = 0x0112;
    private const int MinimizeCommand = 0xF020;
    private const int SizeMessage = 0x0005;
    private const int SizeMinimized = 1;
    private const int ShowNoActivate = 4;

    public static bool HandleMinimize(IntPtr window, int message, IntPtr command)
    {
        if (message == SysCommand && (command.ToInt64() & 0xFFF0) == MinimizeCommand)
            return true;

        // Direct ShowWindow calls bypass WM_SYSCOMMAND. Finish WM_SIZE first,
        // then restore before queued layout and docking can use minimized bounds.
        if (message == SizeMessage && command == SizeMinimized && HwndSource.FromHwnd(window) is { } source)
            source.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (!source.IsDisposed && IsIconic(window))
                    RestoreWindow(window, ShowNoActivate);
            }));
        return false;
    }

    public static IntPtr DesktopHost()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (HasDesktopView(progman))
            return progman;
        for (IntPtr worker = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "WorkerW", null);
             worker != IntPtr.Zero;
             worker = FindWindowEx(IntPtr.Zero, worker, "WorkerW", null))
        {
            if (HasDesktopView(worker))
                return worker;
        }
        return GetShellWindow();
    }

    private static bool HasDesktopView(IntPtr window) => window != IntPtr.Zero
        && FindWindowEx(window, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero;

    public static bool PrimaryButtonDown() => GetAsyncKeyState(Forms.SystemInformation.MouseButtonsSwapped ? 0x02 : 0x01) < 0;

    public static bool EscapeDown() => IsKeyDown(Forms.Keys.Escape);

    public static System.Drawing.Point? MouseMessagePosition(int timestamp)
    {
        if (GetMessageTime() != timestamp)
            return null;
        uint packed = GetMessagePos();
        return new System.Drawing.Point(unchecked((short)packed), unchecked((short)(packed >> 16)));
    }

    public static bool DockModifierDown() =>
        IsKeyDown(Forms.Keys.ShiftKey) && !IsKeyDown(Forms.Keys.ControlKey) && !IsKeyDown(Forms.Keys.Menu) &&
        !IsKeyDown(Forms.Keys.LWin) && !IsKeyDown(Forms.Keys.RWin);

    private static bool IsKeyDown(Forms.Keys key) => GetAsyncKeyState((int)key) < 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct Point(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect(int left, int top, int right, int bottom)
    {
        public int Left = left, Top = top, Right = right, Bottom = bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
        public readonly bool Contains(Rect bounds) =>
            Left <= bounds.Left && Top <= bounds.Top && Right >= bounds.Right && Bottom >= bounds.Bottom;
        public readonly Rect Translate(int dx, int dy) => new(Left + dx, Top + dy, Right + dx, Bottom + dy);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowPos
    {
        public IntPtr Window;
        public IntPtr InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;

        // Shell owner and desktop transitions can request visibility changes even with SWP_NOZORDER.
        public bool ConstrainVisibility(bool visible)
        {
            uint blocked = visible ? HideWindow : ShowWindow;
            if ((Flags & blocked) == 0)
                return false;
            Flags &= ~blocked;
            return true;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? caption);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? caption);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool RestoreWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool SetWindowText(IntPtr window, string text);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern int GetMessageTime();

    [DllImport("user32.dll")]
    private static extern uint GetMessagePos();

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    public static extern IntPtr BeginDeferWindowPos(int count);

    [DllImport("user32.dll")]
    public static extern IntPtr DeferWindowPos(IntPtr batch, IntPtr window, IntPtr after, int x, int y,
        int width, int height, uint flags);

    [DllImport("user32.dll")]
    public static extern bool EndDeferWindowPos(IntPtr batch);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr window, int id);
}
