using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace HanLin.ToDo;

internal sealed partial class DesktopSurface
{
    private const ResizeEdge AllEdges = ResizeEdge.Left | ResizeEdge.Top | ResizeEdge.Right | ResizeEdge.Bottom;
    private static Dictionary<IntPtr, DesktopDock.Group> dockGroups = new();
    private static readonly HashSet<IntPtr> dockSelection = new();
    private static DesktopDock.Group? selectedDock;
    private static DesktopSurface? sweepOwner;
    private static MousePressObserver? dockSelectionPresses;
    private static bool dockRefreshQueued;
    private static bool dockAlignmentQueued;
    private static uint dockRevision;

    private Dictionary<IntPtr, ResizeEdge> shownGuides = new();
    private Dictionary<IntPtr, ResizeEdge> nextGuides = new();
    private readonly List<DesktopDock.Pane> sweepCandidates = new();
    private DesktopDock.Resize? dockResize;
    private ResizeHover? resizeHover;
    private DesktopDock.Group? movingDock;
    private bool dockDragPreview;
    private Point lastSweepPoint;
    private ResizeViewport[]? resizeViewports;
    private readonly List<(DesktopSurface Surface, Native.Rect Before, Native.Rect After)> dragMoves = new();

    private readonly record struct ResizeViewport(int Pane, DesktopSurface Surface, Native.Rect Host, double Scale);
    private readonly record struct ResizeHover(uint Revision, ResizeEdge Requested, bool Together, ResizeEdge? Available);

    private bool IsSweeping => sweepOwner == this;

    private bool IsLinkedDragMember => (activeWindowDrag?.dockResize?.Group ?? activeWindowDrag?.movingDock)?.Panes.Any(
        pane => pane.Handle == registeredHandle) == true;

    private static bool TryGetPane(IntPtr handle, DesktopSurface surface, out DesktopDock.Pane pane)
    {
        pane = default;
        if (!Native.IsWindowVisible(handle))
            return false;

        if (!surface.TryGetDisplayedBounds(out var bounds))
            return false;
        double scale = WindowScale(handle);
        int shadow = ShadowPixels(scale);
        var card = CardBounds(bounds, shadow);
        if (card.Width <= 0 || card.Height <= 0)
            return false;
        var theme = surface.preferences.Theme;
        pane = new DesktopDock.Pane(handle, card, scale, theme.Radius, ToPixels(theme.MinimumWidth, scale) - 2 * shadow,
            ToPixels(theme.MinimumHeight, scale) - 2 * shadow, ToPixels(NoteTheme.MaximumDimension, scale) - 2 * shadow,
            surface.preferences.Locked);
        return true;
    }

    private static DesktopDock.Pane[] GetVisiblePanes() => visibleSurfaces
        .Select(entry => TryGetPane(entry.Key, entry.Value, out var pane) ? pane : default)
        .Where(pane => pane.Handle != IntPtr.Zero)
        .ToArray();

    private void QueueDockRefresh(bool alignSeams = false)
    {
        dockRevision++;
        dockAlignmentQueued |= alignSeams;
        if (dockRefreshQueued || view.Dispatcher.HasShutdownStarted)
            return;
        dockRefreshQueued = true;
        view.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(FlushDockRefresh));
    }

    private static void FlushDockRefresh()
    {
        if (!dockRefreshQueued)
            return;
        dockRefreshQueued = false;
        if (dockAlignmentQueued && activeWindowDrag is null && sweepOwner is null && !committingPlacement &&
            !visibleSurfaces.Any(entry => entry.Value.displayChangePending?.Invoke(entry.Key) == true))
        {
            dockAlignmentQueued = false;
            var alignment = AlignDockSeams();
            if (alignment.Length > 0)
                alignment[0].Before.Surface.PersistPlacements(alignment);
        }
        RefreshDockAppearance();
    }

    private static PlacementChange[] AlignDockSeams(Func<IntPtr, bool>? canAdjust = null)
    {
        var panes = GetVisiblePanes();
        var aligned = panes.ToArray();
        DesktopDock.AlignNearJoins(aligned, canAdjust);
        var changes = new List<PlacementChange>();
        for (int i = 0; i < panes.Length; i++)
        {
            var pane = panes[i];
            if (pane.Card == aligned[i].Card)
                continue;
            if (!visibleSurfaces[pane.Handle].TryReadPlacement(out var before))
                return [];
            var after = before with { Bounds = ToWindowBounds(aligned[i].Card, pane.Scale) };
            if (!after.FitsWorkingArea())
                return [];
            changes.Add(new PlacementChange(before, after));
        }
        if (changes.Count == 0)
            return [];

        var adjusted = changes.ToArray();
        return TryApplyPlacements(adjusted) ? adjusted : [];
    }

    private static IEnumerable<DesktopDock.Group> FindDisplayedGroups(DesktopDock.Pane[] panes, DesktopSurface? drag)
    {
        if (drag is null)
            return DesktopDock.FindGroups(panes);

        // A window can touch several neighbors on the way to its final spot. Only the
        // panes involved at the start of the drag can share its live shadow.
        var moving = drag.placementAtDragStart.Select(placement => placement.Surface.registeredHandle).ToHashSet();
        return DesktopDock.FindGroups(panes.Where(pane => moving.Contains(pane.Handle)).ToArray())
            .Concat(DesktopDock.FindGroups(panes.Where(pane => !moving.Contains(pane.Handle)).ToArray()));
    }

    private static void RefreshDockAppearance()
    {
        dockRevision++;
        var panes = GetVisiblePanes();
        var drag = activeWindowDrag is { dockDragPreview: true } liveDrag ? liveDrag : null;
        var previous = dockGroups;
        dockGroups = new Dictionary<IntPtr, DesktopDock.Group>();
        foreach (var group in FindDisplayedGroups(panes, drag))
        {
            foreach (var pane in group.Panes)
                dockGroups.Add(pane.Handle, group);
            var prior = previous.GetValueOrDefault(group.Panes[0].Handle);
            if (prior is null || !SameAppearance(prior, group))
                DrawDockAppearance(group, prior);
        }
        foreach (var (handle, surface) in visibleSurfaces)
            if (previous.ContainsKey(handle) && !dockGroups.ContainsKey(handle))
                surface.view.SetDockAppearance(null);

        if (drag is null && sweepOwner is null && dockSelection.Count > 0)
        {
            selectedDock = FindSelectedDock(panes);
            if (selectedDock is null)
            {
                ClearDockSelection();
                return;
            }
        }
        DrawDockSelection(sweepOwner is null ? selectedDock : FindSelectedDock(panes));
    }

    private void UpdateDockDragPreview(bool boundsChangedFromStart)
    {
        // A pointer can pass the drag threshold while the snap still holds the windows in place.
        if (dockDragPreview != boundsChangedFromStart)
        {
            dockDragPreview = boundsChangedFromStart;
            QueueDockRefresh();
        }
    }

    private static bool SameAppearance(DesktopDock.Group before, DesktopDock.Group after)
    {
        if (before.Panes.Length != after.Panes.Length || before.Bounds.Size != after.Bounds.Size)
            return false;
        int dx = after.Bounds.Left - before.Bounds.Left;
        int dy = after.Bounds.Top - before.Bounds.Top;
        for (int i = 0; i < before.Panes.Length; i++)
        {
            var old = before.Panes[i];
            var pane = after.Panes[i];
            var card = old.Card;
            card.Offset(dx, dy);
            if (old.Handle != pane.Handle || old.Scale != pane.Scale || old.Radius != pane.Radius || card != pane.Card)
                return false;
        }
        return true;
    }

    private static CornerRadius OuterCorners(DesktopDock.Group group)
    {
        var bounds = group.Bounds;
        return new CornerRadius(
            group.Panes.First(pane => pane.Card.Left == bounds.Left && pane.Card.Top == bounds.Top).Radius,
            group.Panes.First(pane => pane.Card.Right == bounds.Right && pane.Card.Top == bounds.Top).Radius,
            group.Panes.First(pane => pane.Card.Right == bounds.Right && pane.Card.Bottom == bounds.Bottom).Radius,
            group.Panes.First(pane => pane.Card.Left == bounds.Left && pane.Card.Bottom == bounds.Bottom).Radius);
    }

    private static void DrawDockAppearance(DesktopDock.Group group, DesktopDock.Group? previous)
    {
        bool rectangle = group.IsRectangle;
        var corners = group.Panes.ToDictionary(pane => pane.Handle, pane => DesktopDockShadow.Corners(pane, group.Joins));
        var outer = rectangle ? OuterCorners(group) : new CornerRadius();
        bool sameOuter = rectangle && previous is { IsRectangle: true } && group.Bounds == previous.Bounds &&
            outer == OuterCorners(previous);
        Geometry silhouette;
        if (rectangle)
        {
            silhouette = DesktopDockShadow.CardGeometry(group.Bounds, outer, group.Panes[0].Scale);
        }
        else
        {
            var union = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var pane in group.Panes)
                union.Children.Add(DesktopDockShadow.CardGeometry(pane.Card, corners[pane.Handle], pane.Scale));
            union.Freeze();
            silhouette = union;
        }

        // Draw the dividers once in group coordinates, then show each card's clipped portion
        // in its own viewport so the line follows the same z-order and live resize as the card.
        Geometry? dividers = null;
        // A rectangular group assigns exterior padding to the pane directly inside that edge.
        // With the same outer outline, stationary panes need no shadow or divider redraw.
        Geometry covered = silhouette;
        foreach (var pane in group.Panes)
        {
            if (sameOuter && previous!.Panes.FirstOrDefault(old => old.Handle == pane.Handle) is { } oldPane &&
                oldPane.Handle != IntPtr.Zero && oldPane.Card == pane.Card && oldPane.Scale == pane.Scale &&
                corners[pane.Handle] == DesktopDockShadow.Corners(oldPane, previous.Joins) &&
                previous.Joins.Where(join => join.First == pane.Handle || join.Last == pane.Handle)
                    .SequenceEqual(group.Joins.Where(join => join.First == pane.Handle || join.Last == pane.Handle)))
                continue;

            int shadow = ShadowPixels(pane.Scale);
            var bounds = Rectangle.Inflate(pane.Card, shadow, shadow);
            var section = pane.Card;
            if (rectangle)
            {
                section = Rectangle.FromLTRB(section.Left == group.Bounds.Left ? bounds.Left : section.Left,
                    section.Top == group.Bounds.Top ? bounds.Top : section.Top,
                    section.Right == group.Bounds.Right ? bounds.Right : section.Right,
                    section.Bottom == group.Bounds.Bottom ? bounds.Bottom : section.Bottom);
            }
            else
            {
                section = bounds;
            }
            var window = new RectangleGeometry(new Rect(section.Left, section.Top, section.Width, section.Height));
            double inverseScale = 1 / pane.Scale;
            var transform = new Matrix(inverseScale, 0, 0, inverseScale,
                -bounds.Left * inverseScale, -bounds.Top * inverseScale);
            var clip = new CombinedGeometry(GeometryCombineMode.Exclude, window, covered)
            {
                Transform = new MatrixTransform(transform)
            };
            clip.Freeze();
            dividers ??= DesktopDockDividers.CreateGeometry(group);
            var screenToCard = new Matrix(inverseScale, 0, 0, inverseScale,
                -pane.Card.Left * inverseScale, -pane.Card.Top * inverseScale);
            visibleSurfaces[pane.Handle].view.SetDockAppearance(corners[pane.Handle], silhouette, clip, transform,
                (dividers, screenToCard));
            if (!rectangle)
            {
                covered = new CombinedGeometry(GeometryCombineMode.Union, covered, window);
                covered.Freeze();
            }
        }
    }

    private DesktopDock.Resize? ResizePlan(IntPtr handle, ResizeEdge edges, bool resizeTogether)
    {
        if (edges == ResizeEdge.None)
            return null;
        DesktopDock.Group? group = dockGroups.GetValueOrDefault(handle);
        if (resizeTogether && selectedDock is { } selected && dockSelection.Contains(handle))
        {
            var selectedPane = selected.Panes.First(pane => pane.Handle == handle);
            var outside = edges & OuterEdges(selectedPane.Card, selected.Bounds);
            if (outside != ResizeEdge.None)
            {
                group = selected;
                edges = outside;
            }
        }
        if (group is null)
            return null;

        var screen = Forms.Screen.FromHandle(handle);
        int shadow = ShadowPixels(group.Panes[0].Scale);
        var area = Rectangle.Inflate(screen.WorkingArea, -shadow, -shadow);
        var otherWindows = new List<DesktopSnap.Target>();
        foreach (var (other, surface) in visibleSurfaces)
        {
            if (group.Panes.Any(pane => pane.Handle == other) || !TryGetPane(other, surface, out var reference))
                continue;
            otherWindows.Add(new DesktopSnap.Target(other, reference.Card));
        }
        return group.StartResize(handle, edges, area, otherWindows.ToArray(), localResize: !resizeTogether);
    }

    private static ResizeEdge OuterEdges(Rectangle card, Rectangle outer)
    {
        var edges = ResizeEdge.None;
        if (card.Left == outer.Left) edges |= ResizeEdge.Left;
        if (card.Top == outer.Top) edges |= ResizeEdge.Top;
        if (card.Right == outer.Right) edges |= ResizeEdge.Right;
        if (card.Bottom == outer.Bottom) edges |= ResizeEdge.Bottom;
        return edges;
    }

    private void SetWindowCursor(object sender, QueryCursorEventArgs args)
    {
        if (IsSweeping)
        {
            args.Cursor = Cursors.Cross;
            args.Handled = true;
            return;
        }

        var point = Mouse.GetPosition(view);
        ResizeEdge edges = view.ResizeEdgesAt(point);
        bool shiftHeld = Native.DockModifierDown();
        bool move = false;
        bool blocked = false;
        if (dragging)
        {
            edges = resizeEdges;
            move = edges == ResizeEdge.None;
        }
        else if (shiftHeld && edges == ResizeEdge.None && view.IsOnCard(point))
        {
            args.Cursor = Cursors.Cross;
            args.Handled = true;
            return;
        }
        else if (edges != ResizeEdge.None && preferences.Locked)
        {
            blocked = true;
        }
        else if (edges != ResizeEdge.None && ResizeHoverEdges(edges, resizeTogether: shiftHeld) is { } planned)
        {
            edges = planned;
            blocked = edges == ResizeEdge.None;
        }
        else if (!shiftHeld && view.TryGetWindowDrag(args.OriginalSource, point, out edges))
        {
            move = edges == ResizeEdge.None &&
                !(dockSelection.Contains(registeredHandle) && selectedDock?.Panes.Any(pane => pane.Locked) == true);
        }

        args.Cursor = blocked ? Cursors.No : edges switch
        {
            ResizeEdge.Left or ResizeEdge.Right => Cursors.SizeWE,
            ResizeEdge.Top or ResizeEdge.Bottom => Cursors.SizeNS,
            ResizeEdge.TopLeft or ResizeEdge.BottomRight => Cursors.SizeNWSE,
            ResizeEdge.TopRight or ResizeEdge.BottomLeft => Cursors.SizeNESW,
            _ when move => Cursors.SizeAll,
            _ => args.Cursor
        };
        if (blocked || edges != ResizeEdge.None || move)
            args.Handled = true;
    }

    private ResizeEdge? ResizeHoverEdges(ResizeEdge requested, bool resizeTogether)
    {
        if (resizeHover is { } previous && previous.Revision == dockRevision &&
            previous.Requested == requested && previous.Together == resizeTogether)
            return previous.Available;

        FlushDockRefresh();
        var available = ResizePlan(registeredHandle, requested, resizeTogether)?.Edges;
        resizeHover = new ResizeHover(dockRevision, requested, resizeTogether, available);
        return available;
    }

    private void MoveDock(DesktopDock.Group group, int dx, int dy)
    {
        double scale = group.Panes[0].Scale;
        var bounds = ToWindowBounds(group.Bounds, scale);
        int left = Math.Clamp(bounds.Left + dx, moveWorkArea.Left, Math.Max(moveWorkArea.Left, moveWorkArea.Right - bounds.Width));
        int top = Math.Clamp(bounds.Top + dy, moveWorkArea.Top, Math.Max(moveWorkArea.Top, moveWorkArea.Bottom - bounds.Height));
        var raw = new Native.Rect(left, top, left + bounds.Width, top + bounds.Height);
        var snapped = SnapBounds(registeredHandle, raw, moveWorkArea, scale);
        int moveX = snapped.Left - bounds.Left;
        int moveY = snapped.Top - bounds.Top;
        dragMoves.Clear();
        foreach (var pane in group.Panes)
        {
            if (!visibleSurfaces.TryGetValue(pane.Handle, out var surface) || !surface.TryGetDisplayedBounds(out var before))
                return;
            var card = pane.Card;
            card.Offset(moveX, moveY);
            var after = ToWindowBounds(card, scale);
            if (!EqualBounds(before, after))
                dragMoves.Add((surface, before, after));
        }
        if (dragMoves.Count == 0 || TryPlaceWindows(dragMoves))
            UpdateDockDragPreview(moveX != 0 || moveY != 0);
    }

    private void ResizeDock(DesktopDock.Resize resize, int dx, int dy, bool finalPosition)
    {
        Rectangle[] cards = resize.Move(dx, dy);
        var panes = resize.Group.Panes;
        dragMoves.Clear();
        bool boundsChangedFromStart = false;
        for (int i = 0; i < panes.Length; i++)
        {
            var pane = panes[i];
            if (!visibleSurfaces.TryGetValue(pane.Handle, out var surface) || !surface.TryGetDisplayedBounds(out var before))
                return;
            var after = ToWindowBounds(cards[i], pane.Scale);
            if (!EqualBounds(before, after))
                dragMoves.Add((surface, before, after));
            boundsChangedFromStart |= cards[i] != pane.Card;
        }
        if (dragMoves.Count > 0)
        {
            if (TryPreviewResize(resize, cards, finalPosition))
                QueueDockRefresh();
            else if (!TryPlaceWindows(dragMoves))
                return;
        }
        UpdateDockDragPreview(boundsChangedFromStart);

        if (finalPosition)
            return;

        movingGuidePanes.Clear();
        for (int i = 0; i < panes.Length; i++)
        {
            var pane = panes[i];
            var original = pane.Card;
            var current = cards[i];
            var edges = pane.Handle == registeredHandle ? resize.Edges : ResizeEdge.None;
            if (original.Left != current.Left) edges |= ResizeEdge.Left;
            if (original.Right != current.Right) edges |= ResizeEdge.Right;
            if (original.Top != current.Top) edges |= ResizeEdge.Top;
            if (original.Bottom != current.Bottom) edges |= ResizeEdge.Bottom;
            if (edges != ResizeEdge.None)
                movingGuidePanes.Add((pane.Handle, current, edges));
        }
        snapTargets.Clear();
        foreach (var (handle, surface) in visibleSurfaces)
            if (TryGetPane(handle, surface, out var reference))
                snapTargets.Add(new DesktopSnap.Target(handle, reference.Card));
        ShowAlignmentGuides(null, null, resize, cards);
    }

    private bool TryPreviewResize(DesktopDock.Resize resize, Rectangle[] cards, bool finalPosition)
    {
        if (resizeViewports is { Length: 0 })
            return false;

        var panes = resize.Group.Panes;
        if (resizeViewports is null)
        {
            var previews = new ResizeViewport[panes.Length];
            for (int i = 0; i < panes.Length; i++)
            {
                var pane = panes[i];
                if (!Native.GetWindowRect(pane.Handle, out var host))
                    return false;
                previews[i] = new ResizeViewport(i, visibleSurfaces[pane.Handle], host, pane.Scale);
            }
            resizeViewports = previews;
        }

        // Reuse space prepared while the window was hidden. A long drag grows the
        // surface once it actually needs the space and retains it for the next drag.
        Rectangle?[]? envelopes = null;
        for (int i = 0; i < panes.Length; i++)
        {
            var preview = resizeViewports[i];
            var required = ToWindowBounds(cards[i], preview.Scale);
            if (preview.Host.Contains(required))
                continue;

            if (!finalPosition && (envelopes ??= resize.ResizeEnvelopes())[i] is { } envelope)
                required = ToWindowBounds(Rectangle.Union(cards[i], envelope), preview.Scale);
            var host = new Native.Rect(Math.Min(preview.Host.Left, required.Left), Math.Min(preview.Host.Top, required.Top),
                Math.Max(preview.Host.Right, required.Right), Math.Max(preview.Host.Bottom, required.Bottom));
            if (!preview.Surface.ResizeLayerHost(host, preview.Scale))
            {
                // Earlier panes still hold the same visible bounds so normal placement can take over.
                resizeViewports = [];
                return false;
            }
            resizeViewports[i] = preview with { Host = host };
        }

        SetResizeSlots(resizeViewports, cards);
        return true;
    }

    private static void SetResizeSlots(ResizeViewport[] previews, Rectangle[] cards)
    {
        foreach (var preview in previews)
            preview.Surface.SetViewportBounds(ToWindowBounds(cards[preview.Pane], preview.Scale), preview.Host, preview.Scale);
    }

    private static Native.Rect ToWindowBounds(Rectangle card, double scale)
    {
        int pad = ShadowPixels(scale);
        return new Native.Rect(card.Left - pad, card.Top - pad, card.Right + pad, card.Bottom + pad);
    }

    private bool BeginDockSelection(Point point)
    {
        if (!TryGetPane(registeredHandle, this, out var pane) || !pane.Card.Contains(point) || !view.CaptureMouse())
            return false;

        ResetDockSelection();
        sweepOwner = this;
        lastSweepPoint = point;
        dockSelection.Add(registeredHandle);
        view.FocusChrome();
        Mouse.UpdateCursor();
        DrawDockSelection(null);
        dragTimer.Start();
        return true;
    }

    private void SampleDockSelection(Point? location = null)
    {
        if (location is null)
        {
            if (!Native.GetCursorPos(out var position))
                return;
            location = new Point(position.X, position.Y);
        }
        var point = location.Value;
        var origin = lastSweepPoint;
        if (point == origin)
            return;
        lastSweepPoint = point;
        if (dockSelection.Count == visibleSurfaces.Count)
            return;

        var pathBounds = Rectangle.FromLTRB(Math.Min(origin.X, point.X), Math.Min(origin.Y, point.Y),
            Math.Max(origin.X, point.X) + 1, Math.Max(origin.Y, point.Y) + 1);
        sweepCandidates.Clear();
        foreach (var (handle, surface) in visibleSurfaces)
            if (!dockSelection.Contains(handle) && TryGetPane(handle, surface, out var pane) && pane.Card.IntersectsWith(pathBounds))
                sweepCandidates.Add(pane);

        int dx = point.X - origin.X;
        int dy = point.Y - origin.Y;
        int distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
        int samples = (distance + 3) / 4;
        bool changed = false;
        // Keep sampling between mouse events so a quick sweep still reaches each exposed window.
        for (int i = 1; i <= samples && sweepCandidates.Count > 0; i++)
        {
            var hit = new Point(origin.X + dx * i / samples, origin.Y + dy * i / samples);
            IntPtr? target = null;
            for (int candidate = 0; candidate < sweepCandidates.Count; candidate++)
            {
                var pane = sweepCandidates[candidate];
                if (!pane.Card.Contains(hit))
                    continue;
                target ??= Native.WindowFromPoint(new Native.Point(hit.X, hit.Y));
                if (target == IntPtr.Zero)
                    break;
                if (target != pane.Handle)
                    continue;

                dockSelection.Add(pane.Handle);
                sweepCandidates.RemoveAt(candidate);
                changed = true;
                break;
            }
        }
        if (changed)
            DrawDockSelection(FindSelectedDock(GetVisiblePanes()));
    }

    private static DesktopDock.Group? FindSelectedDock(DesktopDock.Pane[] panes)
    {
        if (dockSelection.Count < 2)
            return null;
        return DesktopDock.FindGroups(panes.Where(pane => dockSelection.Contains(pane.Handle)).ToArray())
            .FirstOrDefault(group => group.Panes.Length == dockSelection.Count && group.IsRectangle);
    }

    private static void DrawDockSelection(DesktopDock.Group? outline)
    {
        bool preview = sweepOwner is not null;
        Rectangle bounds = outline?.Bounds ?? Rectangle.Empty;
        foreach (var (handle, surface) in visibleSurfaces)
        {
            var edges = ResizeEdge.None;
            if (dockSelection.Contains(handle))
                edges = outline is null ? AllEdges : OuterEdges(outline.Panes.First(pane => pane.Handle == handle).Card, bounds);
            surface.view.ShowDockSelection(edges, preview);
        }
    }

    private static void ClearDockSelection()
    {
        if (dockSelection.Count == 0)
            return;
        ResetDockSelection();
        DrawDockSelection(null);
    }

    private static void ResetDockSelection()
    {
        dockSelectionPresses?.Dispose();
        dockSelectionPresses = null;
        dockSelection.Clear();
        selectedDock = null;
        dockRevision++;
    }

    private void ObserveDockSelectionPress(Point point)
    {
        if (dockSelectionPresses is not { } observer || selectedDock is null || activeWindowDrag is not null ||
            view.Dispatcher.HasShutdownStarted)
            return;

        // Keep hit-testing and visual changes out of the system mouse callback.
        view.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (dockSelectionPresses != observer || selectedDock is not { } selection || activeWindowDrag is not null)
                return;
            if (selection.Bounds.Contains(point) && dockSelection.Contains(Native.WindowFromPoint(new Native.Point(point.X, point.Y))))
                return;
            ClearDockSelection();
        }));
    }

    private void DismissOtherDockSelection(object sender, MouseButtonEventArgs args)
    {
        if (selectedDock is not null && activeWindowDrag is null && !dockSelection.Contains(registeredHandle))
            ClearDockSelection();
    }

    private void EndDockSelection(bool cancel = false, Point? releasePosition = null)
    {
        if (!IsSweeping)
            return;
        if (!cancel && view.IsMouseCaptured && (releasePosition is not null || Native.PrimaryButtonDown()))
            SampleDockSelection(releasePosition);
        sweepOwner = null;
        dragTimer.Stop();
        selectedDock = cancel ? null : FindSelectedDock(GetVisiblePanes());
        if (selectedDock is null)
            dockSelection.Clear();
        DrawDockSelection(selectedDock);
        if (view.IsMouseCaptured)
            view.ReleaseMouseCapture();
        if (selectedDock is not null)
            dockSelectionPresses = new MousePressObserver(ObserveDockSelectionPress);
        QueueDockRefresh();
        Mouse.UpdateCursor();
    }

    private void FinishPointerGesture(Point? releasePosition = null)
    {
        if (IsSweeping)
        {
            EndDockSelection(cancel: !view.IsMouseCaptured && Native.PrimaryButtonDown(), releasePosition);
            return;
        }
        if (dragging)
        {
            if (view.IsMouseCaptured && (releasePosition ?? pendingDragPosition) is { } endpoint)
            {
                HideSnapGuides();
                MoveFromPoint(endpoint, finalPosition: true);
            }
            EndDrag(cancel: !view.IsMouseCaptured && Native.PrimaryButtonDown());
        }
    }

    private void FinishBeforeHiding()
    {
        EndDockSelection(cancel: true);
        EndDrag();
    }

    private void HandleDockEscape(KeyEventArgs args)
    {
        if (dockSelection.Count == 0)
            return;
        args.Handled = sweepOwner is not null;
        sweepOwner?.EndDockSelection(cancel: true);
        ClearDockSelection();
    }
}
