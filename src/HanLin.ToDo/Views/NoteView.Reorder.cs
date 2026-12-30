using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal sealed partial class NoteView
{
    private sealed class TaskRow(TodoItem item, Grid header)
    {
        // Offsets move when another Markdown line is inserted or removed.
        public TodoItem Item { get; set; } = item;
        public Border Face { get; } = new();
        public Border Feedback { get; } = new() { CornerRadius = new CornerRadius(5), Opacity = 0, IsHitTestVisible = false };
        public CheckBox Check { get; } = new();
        public Grid Header { get; } = header;
        public Thumb? ReorderGrip { get; set; }
        public Thumb? Handle => ReorderGrip is { Visibility: Visibility.Visible } ? ReorderGrip : null;
    }

    private void UpdateReorderHandle(TaskRow row, bool enabled)
    {
        if (enabled && row.ReorderGrip == null)
        {
            row.ReorderGrip = CreateRowHandle(row.Item.Title, row.Face, row.Item.Done ? completed : pending,
                move => MoveTask(row.Item, move));
            row.Header.Children.Insert(0, row.ReorderGrip);
        }
        if (row.ReorderGrip is { } grip && (grip.Visibility == Visibility.Visible) != enabled)
            grip.Visibility = enabled ? Visibility.Visible : Visibility.Hidden;
        UpdateHandleColumn(row);
    }

    private void UpdateHandleColumn(TaskRow row)
    {
        // Keep titles steady during search, but reclaim the gutter on narrow notes.
        double width = selecting || (compactRows && row.Handle == null) ? 0 : RowHandleWidth;
        var column = row.Header.ColumnDefinitions[0];
        if (column.Width.Value != width)
            column.Width = new GridLength(width);
    }

    private readonly record struct RowMove(int From, int To, double[]? PreviousTops);
    private sealed record RowDrag(Thumb Handle, Border[] Group, int OriginalIndex, Point Origin,
        Vector GrabOffset, Panel? DropArea)
    {
        public Border Source => Group[OriginalIndex];
    }

    private sealed record RowDragPreview(Grid Ghost, TranslateTransform Position, double RowHeight);
    private const int ReorderMotionMs = 160;

    private readonly Dictionary<TodoItem, TaskRow> taskRows = [];
    private readonly DispatcherTimer rowReorderTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly Canvas rowDragLayer = new() { IsHitTestVisible = false, ClipToBounds = true };
    private RowDrag? rowDrag;
    private RowDragPreview? rowDragPreview;
    private int dragDestination;

    private bool CanReorder => !selecting && SearchQuery.Length == 0 && ActiveView != TodoViews.Trash && !IsEditingTask;

    private Thumb CreateRowHandle(string title, Border face, Panel group, Action<RowMove> move, bool limitToGroup = false)
    {
        var handle = new Thumb
        {
            Style = (Style)Application.Current.FindResource("SoftTaskHandle"),
            ToolTip = "拖动排序，也可按上下键移动。"
        };
        handle.AutomationName("拖动排序 " + title);
        handle.DragStarted += (_, _) =>
        {
            if (!CanReorder)
                return;
            handle.Focus();
            var faces = group.Children.OfType<Border>().ToArray();
            int index = Array.IndexOf(faces, face);
            if (index < 0 || faces.Length < 2)
                return;
            Point origin = Mouse.GetPosition(rowDragLayer);
            rowDrag = new(handle, faces, index, origin,
                origin - face.TranslatePoint(new Point(), rowDragLayer), limitToGroup ? group : null);
        };
        handle.DragDelta += (_, _) => ContinueRowDrag();
        handle.DragCompleted += (_, args) =>
        {
            if (rowDrag is not { } drag || drag.Handle != handle)
                return;
            if (!args.Canceled && CanReorder && rowDragPreview is { } preview)
            {
                ContinueRowDrag();
                if (dragDestination != drag.OriginalIndex)
                {
                    CommitRowMove(drag.Group, drag.OriginalIndex, dragDestination, move, preview);
                    return;
                }
            }
            ClearRowDrag(animateReset: true);
        };
        handle.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && handle.IsDragging)
            {
                handle.CancelDrag();
                args.Handled = true;
            }
            else if (!handle.IsDragging && CanReorder && args.Key is Key.Up or Key.Down)
            {
                var faces = group.Children.OfType<Border>().ToArray();
                int index = Array.IndexOf(faces, face);
                int destination = index + (args.Key == Key.Up ? -1 : 1);
                if (index >= 0 && destination >= 0 && destination < faces.Length)
                    CommitRowMove(faces, index, destination, move);
                args.Handled = true;
            }
        };
        return handle;
    }

    private void ContinueRowDrag()
    {
        if (rowDrag is not { } drag)
            return;
        Point cursor = Mouse.GetPosition(rowDragLayer);
        var preview = rowDragPreview;
        if (preview is null)
        {
            if (Math.Abs(cursor.X - drag.Origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(cursor.Y - drag.Origin.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            preview = rowDragPreview = CreateRowDragPreview(drag.Source);
            dragDestination = drag.OriginalIndex;
            rowDragLayer.Children.Add(preview.Ghost);
            Ui.Fade(drag.Source, drag.Source.Opacity, 0, Ui.FastMotion);
        }

        double left = RowBounds(drag.Source).Left;
        preview.Position.X = Math.Clamp(cursor.X - drag.GrabOffset.X, left - 8, left + 8);
        preview.Position.Y = cursor.Y - drag.GrabOffset.Y;
        ShowDragDestination(drag, preview, CanDropAt(drag, cursor) ? FindDragDestination(drag, cursor.Y) : drag.OriginalIndex);
        rowReorderTimer.IsEnabled = RowDragScrollStep(drag, cursor) != 0;
    }

    private static RowDragPreview CreateRowDragPreview(Border row)
    {
        var position = new TranslateTransform();
        var ghost = new Grid
        {
            Width = row.ActualWidth, Height = row.ActualHeight, Opacity = 0, RenderTransform = position,
            RenderTransformOrigin = new Point(0.5, 0.5), UseLayoutRounding = false
        };
        var edge = new Border
        {
            CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 14, ShadowDepth = 3, Opacity = 0.22 }
        };
        edge.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        edge.SetResourceReference(BorderBrushProperty, "EdgeBrush");
        ghost.Children.Add(edge);
        // Copy the content inside the row so dimming the original does not also dim the preview.
        ghost.Children.Add(new Rectangle
        {
            Fill = new VisualBrush(row.Child)
            {
                AutoLayoutContent = false, Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(row.RenderSize)
            }
        });

        Ui.Fade(ghost, 0.7, 0.94, Ui.FastMotion);
        return new(ghost, position, row.ActualHeight + row.Margin.Top + row.Margin.Bottom);
    }

    private int FindDragDestination(RowDrag drag, double y)
    {
        // The displayed group is ordered top to bottom. Find the first midpoint below the cursor.
        int first = 0;
        int last = drag.Group.Length;
        while (first < last)
        {
            int middle = first + (last - first) / 2;
            Rect bounds = RowBounds(drag.Group[middle]);
            if (y < bounds.Top + bounds.Height / 2)
                last = middle;
            else
                first = middle + 1;
        }

        return first - (first > drag.OriginalIndex ? 1 : 0);
    }

    private Rect RowBounds(Border row)
    {
        // Use the arranged position so animated rows cannot move their own hit thresholds.
        var parent = (UIElement)VisualTreeHelper.GetParent(row);
        var offset = VisualTreeHelper.GetOffset(row);
        return new Rect(parent.TranslatePoint(new Point(offset.X, offset.Y), rowDragLayer), row.RenderSize);
    }

    private bool CanDropAt(RowDrag drag, Point cursor)
    {
        if (drag.DropArea is { } area)
        {
            var viewport = new Rect(0, 0, taskScroll.ViewportWidth, rowDragLayer.ActualHeight);
            return viewport.Contains(cursor) && new Rect(area.TranslatePoint(new Point(), rowDragLayer), area.RenderSize)
                .Contains(cursor);
        }
        return cursor.X >= -16 && cursor.X <= rowDragLayer.ActualWidth + 16 &&
            cursor.Y >= -18 && cursor.Y <= rowDragLayer.ActualHeight + 18;
    }

    private void ScrollRowDrag()
    {
        double step = rowDrag is { } drag ? RowDragScrollStep(drag, Mouse.GetPosition(rowDragLayer)) : 0;
        if (step == 0)
        {
            rowReorderTimer.Stop();
            return;
        }
        taskScroll.ScrollToVerticalOffset(Math.Clamp(taskScroll.VerticalOffset + step, 0, taskScroll.ScrollableHeight));
    }

    private double RowDragScrollStep(RowDrag drag, Point cursor)
    {
        double viewport = rowDragLayer.ActualHeight;
        if (viewport <= 0 || !CanDropAt(drag, cursor))
            return 0;
        double edge = Math.Min(44, viewport / 3);
        if (cursor.Y < edge && taskScroll.VerticalOffset > 0)
            return -ScrollStep(cursor.Y, edge);
        if (cursor.Y > viewport - edge && taskScroll.VerticalOffset < taskScroll.ScrollableHeight)
            return ScrollStep(viewport - cursor.Y, edge);
        return 0;
    }

    // Scrolling ramps up as the cursor approaches the edge, so long lists stay reachable.
    private static double ScrollStep(double distanceToEdge, double edge)
    {
        double closeness = Math.Clamp(1 - distanceToEdge / edge, 0, 1);
        return 2 + 9 * closeness;
    }

    private void ShowDragDestination(RowDrag drag, RowDragPreview preview, int destination)
    {
        int previous = dragDestination;
        if (previous == destination)
            return;
        dragDestination = destination;
        int origin = drag.OriginalIndex;
        bool animate = Ui.MotionEnabled;
        // Only the rows between the two destinations change their offsets.
        for (int i = Math.Min(previous, destination); i <= Math.Max(previous, destination); i++)
        {
            if (i == origin)
                continue;
            double shift = i >= destination && i < origin ? preview.RowHeight
                : i > origin && i <= destination ? -preview.RowHeight : 0;
            ShiftRow(drag.Group[i], shift, animate);
        }
    }

    private static void ShiftRow(Border row, double to, bool animate, double? from = null)
    {
        if (row.RenderTransform is not TranslateTransform shift)
        {
            if (to == 0 && from is null)
                return;
            shift = new TranslateTransform();
            row.RenderTransform = shift;
        }
        double start = from ?? shift.Y;
        if (animate)
        {
            if (from is null && Math.Abs(((double)shift.GetAnimationBaseValue(TranslateTransform.YProperty)) - to) < 0.1)
                return;
            shift.Y = to;
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(start, to, TimeSpan.FromMilliseconds(ReorderMotionMs))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
        }
        else
        {
            shift.BeginAnimation(TranslateTransform.YProperty, null);
            shift.Y = to;
        }
    }

    private void ClearRowDrag(bool animateReset = false)
    {
        rowReorderTimer.Stop();
        var drag = rowDrag;
        rowDrag = null;
        if (drag is null)
            return;
        if (rowDragPreview is { } preview)
        {
            rowDragLayer.Children.Remove(preview.Ghost);
            rowDragPreview = null;
            bool animate = animateReset && Ui.MotionEnabled;
            foreach (var face in drag.Group)
                ShiftRow(face, 0, animate);
            Ui.Fade(drag.Source, drag.Source.Opacity, 1, animateReset ? Ui.FastMotion : 0);
        }
        if (drag.Handle.IsDragging)
            drag.Handle.CancelDrag();
    }

    private void CommitRowMove(Border[] faces, int from, int to, Action<RowMove> move, RowDragPreview? preview = null)
    {
        double[]? tops = null;
        if (Ui.MotionEnabled)
        {
            var next = faces.ToList();
            Border source = next[from];
            next.RemoveAt(from);
            next.Insert(to, source);
            tops = next.Select(face => face == source && preview is not null
                ? preview.Position.Y : face.TranslatePoint(new Point(), rowDragLayer).Y).ToArray();
        }
        ClearRowDrag();
        move(new RowMove(from, to, tops));
    }

    private void AnimateRowMove(IEnumerable<Border> rows, RowMove move)
    {
        if (move.PreviousTops is not { } tops)
            return;
        var faces = rows.ToArray();
        if (faces.Length != tops.Length)
            return;
        taskScroll.UpdateLayout();
        for (int i = 0; i < faces.Length; i++)
        {
            double delta = tops[i] - RowBounds(faces[i]).Y;
            if (Math.Abs(delta) > 0.5)
                ShiftRow(faces[i], 0, animate: true, from: delta);
        }
    }

    private void MoveTask(TodoItem item, RowMove move)
    {
        var target = rowOrder.Where(peer => InSameOrderGroup(item, peer)).ElementAtOrDefault(move.To);
        if (target is null)
            return;
        var order = VisibleTasks();
        var peers = order.Where(peer => InSameOrderGroup(item, peer)).ToList();
        int prior = peers.IndexOf(item);
        int targetIndex = peers.IndexOf(target);
        if (prior < 0 || targetIndex < 0 || prior == targetIndex)
            return;

        peers.RemoveAt(prior);
        peers.Insert(targetIndex, item);
        int index = 0;
        for (int slot = 0; slot < order.Length; ++slot)
            if (InSameOrderGroup(item, order[slot]))
                order[slot] = peers[index++];

        bool keepFocus = taskRows.TryGetValue(item, out var source) && source.Handle?.IsKeyboardFocused == true;
        ReorderRequested?.Invoke(order);
        var updated = VisibleTasks().Where(peer => InSameOrderGroup(item, peer)).ToArray();
        if (!updated.Select(peer => peer.Line).SequenceEqual(peers.Select(peer => peer.Line)) ||
            !taskRows.TryGetValue(updated[targetIndex], out var row) || ReferenceEquals(row, source))
            return;

        AnimateRowMove(updated.Where(taskRows.ContainsKey).Select(peer => taskRows[peer].Face), move);
        if (keepFocus)
            row.Handle?.Focus();
        Ui.FadeDecoration(row.Feedback, 1, 0);
    }

    private static bool InSameOrderGroup(TodoItem first, TodoItem second) =>
        first.Done == second.Done;

}
