using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Input;
using Forms = System.Windows.Forms;
using Rectangle = System.Drawing.Rectangle;

namespace HanLin.ToDo;

internal sealed partial class DesktopSurface
{
    private const int PlacementHistoryLimit = 64;
    private static readonly List<PlacementEdit> undoPlacements = [];
    private static readonly List<PlacementEdit> redoPlacements = [];
    private static DesktopSurface? activeWindowDrag;
    private static bool committingPlacement;

    private WindowPlacement[] placementAtDragStart = [];
    private string? placementNotice;

    public readonly record struct PlacementUpdate(Guid? TextNoteId, NotePlacement Placement);
    private Guid? TextNoteId { get; }

    private readonly record struct WindowPlacement(DesktopSurface Surface, Native.Rect Bounds, int Dpi)
    {
        public bool Matches(WindowPlacement position) => Dpi == position.Dpi && EqualBounds(Bounds, position.Bounds);

        public bool FitsWorkingArea()
        {
            var rect = Rectangle.FromLTRB(Bounds.Left, Bounds.Top, Bounds.Right, Bounds.Bottom);
            return FrameArea(Forms.Screen.FromRectangle(rect).WorkingArea, Dpi / 96.0).Contains(rect);
        }
    }

    private readonly record struct PlacementChange(WindowPlacement Before, WindowPlacement After);
    private sealed record PlacementEdit(PlacementChange[] Changes, long Time);

    private bool TryReadPlacement(out WindowPlacement placement)
    {
        if (source is { IsDisposed: false } host && TryGetDisplayedBounds(out var bounds))
        {
            placement = new WindowPlacement(this, bounds, (int)Math.Round(96 * WindowScale(host.Handle)));
            return true;
        }
        placement = default;
        return false;
    }

    private WindowPlacement[] CaptureDragPlacement(DesktopDock.Group? group)
    {
        if (group is null)
            return TryReadPlacement(out var origin) ? [origin] : [];

        var panes = group.Panes;
        var positions = new WindowPlacement[panes.Length];
        for (int i = 0; i < panes.Length; i++)
            if (!visibleSurfaces.TryGetValue(panes[i].Handle, out var surface) || !surface.TryReadPlacement(out positions[i]))
                return [];

        return positions;
    }

    private void FinishPlacementDrag(bool cancel)
    {
        var start = placementAtDragStart;
        placementAtDragStart = [];
        var changed = new List<PlacementChange>();
        foreach (var before in start)
        {
            if (!before.Surface.TryReadPlacement(out var after))
                return;
            if (!before.Matches(after))
                changed.Add(new PlacementChange(before, after));
        }
        if (changed.Count == 0)
            return;

        var changes = changed.ToArray();
        if (cancel)
        {
            if (!TryApplyPlacements(Reverse(changes)))
                ShowPlacementNotice("未能恢复拖动前的窗口布局。");
        }
        else if (PersistPlacements(changes))
        {
            RememberPlacement(changes);
        }
    }

    public bool RecordSizeChange(Func<bool> apply)
    {
        bool captured = TryReadPlacement(out var before);
        if (!apply())
            return false;

        if (captured && TryReadPlacement(out var after) && !before.Matches(after))
            RememberPlacement([new PlacementChange(before, after)]);
        return true;
    }

    private static void RememberPlacement(PlacementChange[] changes)
    {
        undoPlacements.Add(new PlacementEdit(changes, Stopwatch.GetTimestamp()));
        if (undoPlacements.Count > PlacementHistoryLimit)
            undoPlacements.RemoveAt(0);
        redoPlacements.Clear();
    }

    public static void ResetDisplayGestures()
    {
        sweepOwner?.EndDockSelection(cancel: true);
        if (activeWindowDrag is { } drag)
        {
            // The previous monitor may already be gone. Restore from the cached
            // layout instead of moving native windows back to that monitor here.
            drag.placementAtDragStart = [];
            drag.EndDrag(cancel: true);
        }
        ClearDockSelection();
        undoPlacements.Clear();
        redoPlacements.Clear();
    }

    public static bool ApplyDisplayPlacements(Action apply, IReadOnlyList<(DesktopSurface Surface, NotePlacement Placement)> placements)
    {
        committingPlacement = true;
        try
        {
            apply();
            var moves = new List<(DesktopSurface Surface, Native.Rect Before, Native.Rect After)>();
            foreach (var (surface, placement) in placements)
            {
                if (!surface.TryGetDisplayedBounds(out var before))
                    continue;
                var bounds = placement.BoundsAt(placement.Pixels?.Dpi ?? 96);
                moves.Add((surface, before, new Native.Rect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom)));
            }
            if (!TryPlaceWindows(moves))
                return false;
            foreach (var (surface, _, after) in moves)
            {
                if (surface.source is not { IsDisposed: false } host || !Native.GetWindowRect(host.Handle, out var frame))
                    return false;
                surface.SetViewportBounds(after, frame, WindowScale(host.Handle));
            }
            return moves.All(move => move.Surface.TryGetDisplayedBounds(out var current) && EqualBounds(current, move.After));
        }
        finally
        {
            committingPlacement = false;
            dockAlignmentQueued = false;
            RefreshDockAppearance();
        }
    }

    private void HandleWindowKey(object sender, KeyEventArgs args)
    {
        UpdateCursorForShift(args);
        if (args.Key == Key.Escape)
        {
            if (activeWindowDrag is { } drag)
            {
                args.Handled = true;
                drag.EndDrag(cancel: true);
            }
            else
            {
                HandleDockEscape(args);
            }
            return;
        }

        var modifiers = args.KeyboardDevice.Modifiers;
        bool undo = args.Key == Key.Z && modifiers == ModifierKeys.Control;
        bool redo = args.Key == Key.Y && modifiers == ModifierKeys.Control;
        if ((!undo && !redo) || view.IsEditingText(args.OriginalSource) || view is NoteView { IsPickerOpen: true })
            return;

        args.Handled = true;
        if (!args.IsRepeat && activeWindowDrag is null && sweepOwner is null)
            RestorePlacement(redo);
    }

    private void RestorePlacement(bool redo)
    {
        var history = redo ? redoPlacements : undoPlacements;
        var pendingDelete = redo ? null : view as NoteView;
        while (history.Count != 0)
        {
            var edit = history[^1];
            if (pendingDelete?.DeleteUndoTime > edit.Time)
                break;

            var changes = redo ? edit.Changes : Reverse(edit.Changes);
            if (changes.Any(change => !change.Before.Surface.TryReadPlacement(out var current) ||
                !change.Before.Matches(current)))
            {
                // A window was re-created or repositioned outside the history.
                history.RemoveAt(history.Count - 1);
                continue;
            }

            if (changes.Any(change => change.Before.Surface.preferences.Locked))
            {
                ShowPlacementNotice(redo ? "请解锁相关窗口后再重做布局。" : "请解锁相关窗口后再撤销布局。");
                return;
            }

            if (changes.Any(change => !change.After.FitsWorkingArea()) || !TryApplyPlacements(changes))
            {
                ShowPlacementNotice("当前屏幕无法恢复这一步窗口布局。");
                return;
            }

            if (PersistPlacements(changes))
            {
                history.RemoveAt(history.Count - 1);
                if (redo)
                    undoPlacements.Add(edit with { Time = Stopwatch.GetTimestamp() });
                else
                    redoPlacements.Add(edit);
            }
            return;
        }

        if (pendingDelete is { DeleteUndoTime: > 0 })
            pendingDelete.UndoDelete();
    }

    private static PlacementChange[] Reverse(PlacementChange[] changes) =>
        changes.Select(change => new PlacementChange(change.After, change.Before)).ToArray();

    private static bool TryApplyPlacements(PlacementChange[] changes)
    {
        var moves = changes.Select(change =>
            (change.Before.Surface, Before: change.Before.Bounds, After: change.After.Bounds)).ToArray();
        if (!TryPlaceWindows(moves))
            return false;
        if (changes.All(change => change.After.Surface.TryReadPlacement(out var current) && change.After.Matches(current)))
            return true;

        var rollback = new List<(DesktopSurface Surface, Native.Rect Before, Native.Rect After)>();
        foreach (var move in moves)
            if (move.Surface.TryGetDisplayedBounds(out var actual) && !EqualBounds(actual, move.Before))
                rollback.Add((move.Surface, actual, move.Before));
        TryPlaceWindows(rollback);
        return false;
    }

    private static bool TryPlaceWindows(IReadOnlyList<(DesktopSurface Surface, Native.Rect Before, Native.Rect After)> moves)
    {
        var hosts = new (IntPtr Handle, Native.Rect Before, Native.Rect After, double Scale)[moves.Count];
        int hostMoves = 0;
        for (int i = 0; i < moves.Count; i++)
        {
            var (surface, before, after) = moves[i];
            if (surface.source is not { IsDisposed: false } host ||
                !Native.GetWindowRect(host.Handle, out var frame) ||
                !EqualBounds(surface.DisplayedBounds(frame), before))
                return false;
            var target = surface.HostBoundsFor(frame, after);
            hosts[i] = (host.Handle, frame, target, WindowScale(host.Handle));
            if (!EqualBounds(frame, target))
                hostMoves++;
        }

        if (hostMoves != 0)
        {
            IntPtr batch = Native.BeginDeferWindowPos(hostMoves);
            for (int i = 0; i < hosts.Length && batch != IntPtr.Zero; i++)
            {
                var (handle, before, after, scale) = hosts[i];
                if (EqualBounds(before, after))
                    continue;
                moves[i].Surface.SetViewportBounds(moves[i].After, after, scale);
                batch = Native.DeferWindowPos(batch, handle, IntPtr.Zero, after.Left, after.Top, after.Width, after.Height,
                    PlacementFlags(before, after));
            }
            if (batch == IntPtr.Zero || !Native.EndDeferWindowPos(batch) ||
                hosts.Any(host => !Native.GetWindowRect(host.Handle, out var actual) || !EqualBounds(actual, host.After)))
            {
                for (int i = 0; i < hosts.Length; i++)
                {
                    var (handle, before, _, scale) = hosts[i];
                    moves[i].Surface.SetViewportBounds(moves[i].Before, before, scale);
                    if (Native.GetWindowRect(handle, out var actual))
                        PlaceWindow(handle, actual, before);
                }
                return false;
            }
        }

        for (int i = 0; i < hosts.Length; i++)
        {
            var (_, before, after, scale) = hosts[i];
            if (!EqualBounds(before, after))
                continue;
            moves[i].Surface.SetViewportBounds(moves[i].After, after, scale);
            moves[i].Surface.QueueDockRefresh();
        }
        return true;
    }

    private bool PersistPlacements(PlacementChange[] changes)
    {
        committingPlacement = true;
        try
        {
            var updates = new PlacementUpdate[changes.Length];
            for (int i = 0; i < changes.Length; i++)
                updates[i] = changes[i].After.Surface.GetPlacementUpdate(changes[i]);
            if (!savePlacements(updates))
            {
                bool restored = TryApplyPlacements(Reverse(changes));
                ShowPlacementNotice(restored ? "无法保存窗口布局。" : "布局保存失败，无法恢复原来的窗口位置。");
                return false;
            }
            if (placementNotice is { } message)
            {
                placementNotice = null;
                view.ClearNotice(message);
            }
            return true;
        }
        finally
        {
            committingPlacement = false;
            QueueDockRefresh();
        }
    }

    private void ShowPlacementNotice(string message)
    {
        placementNotice = message;
        view.ShowNotice(message);
    }

    private PlacementUpdate GetPlacementUpdate(PlacementChange change)
    {
        var window = change.After.Bounds;
        double scale = change.After.Dpi / 96.0;
        var pixels = new NotePixels(window.Width, window.Height, change.After.Dpi);
        var theme = (preferences.Theme with { Width = ToCardUnits(window.Width, scale), Height = ToCardUnits(window.Height, scale) })
            .Normalize();
        return new PlacementUpdate(TextNoteId, new NotePlacement
        {
            Left = window.Left, Top = window.Top, Width = theme.Width, Height = theme.Height, Scale = theme.Scale, Pixels = pixels
        });
    }
}
