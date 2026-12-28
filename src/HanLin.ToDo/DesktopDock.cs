using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace HanLin.ToDo;

internal static class DesktopDock
{
    public readonly record struct Pane(IntPtr Handle, Rectangle Card, double Scale, int Radius,
        int MinimumWidth, int MinimumHeight, int MaximumSize, bool Locked);
    public readonly record struct Join(IntPtr First, IntPtr Last, bool AlongX, int At, int From, int To);
    // A null moving handle represents the proportional resize of the entire group.
    public readonly record struct SizeGuide(IntPtr? Moving, IntPtr Reference, ResizeEdge Edges, DesktopSnap.SizeMatch Size);
    // The other rounding of an odd split can show a guide without creating a second magnetic stop.
    internal readonly record struct SizeStop(int Delta, SizeGuide Guide,
        Rectangle? ReferenceCard = null, IntPtr? Companion = null, int? AlternateDelta = null);

    public sealed class Group(Pane[] panes, Join[] joins)
    {
        public Pane[] Panes { get; } = panes;
        public Join[] Joins { get; } = joins;
        public Rectangle Bounds { get; } = panes.Select(pane => pane.Card).Aggregate(Rectangle.Union);
        public bool IsRectangle => Panes.Sum(pane => (long)pane.Card.Width * pane.Card.Height) ==
            (long)Bounds.Width * Bounds.Height;

        public Resize StartResize(IntPtr handle, ResizeEdge edges, Rectangle area, DesktopSnap.Target[]? otherWindows = null,
            bool localResize = false)
        {
            var pane = Panes.First(pane => pane.Handle == handle);
            var across = edges & (ResizeEdge.Left | ResizeEdge.Right);
            var down = edges & (ResizeEdge.Top | ResizeEdge.Bottom);
            var references = otherWindows ?? [];
            bool atOuterX = across == ResizeEdge.Left ? pane.Card.Left == Bounds.Left : pane.Card.Right == Bounds.Right;
            bool atOuterY = down == ResizeEdge.Top ? pane.Card.Top == Bounds.Top : pane.Card.Bottom == Bounds.Bottom;
            bool preserveTiling = across != ResizeEdge.None && down != ResizeEdge.None && !atOuterX && !atOuterY && IsRectangle;
            return new Resize(this, across, down,
                across == ResizeEdge.None ? null : PlanAxis(pane, true, across == ResizeEdge.Left, area, localResize, references),
                down == ResizeEdge.None ? null : PlanAxis(pane, false, down == ResizeEdge.Top, area, localResize, references),
                references, preserveTiling);
        }

        private AxisDrag? PlanAxis(Pane pane, bool alongX, bool leading, Rectangle area, bool localResize,
            DesktopSnap.Target[] references)
        {
            if (pane.Locked)
                return null;

            int at = leading ? Near(pane.Card, alongX) : Far(pane.Card, alongX);
            int outer = leading ? Near(Bounds, alongX) : Far(Bounds, alongX);
            bool rectangleEdge = at == outer && IsRectangle;
            // An exposed edge can still move when proportional resize would move a locked pane.
            return rectangleEdge && !localResize && !Panes.Any(member => member.Locked)
                ? PlanOuterEdge(alongX, leading, area, references)
                : PlanDivider(pane, alongX, leading, at, area, localDivider: localResize || rectangleEdge, references: references);
        }

        private AxisDrag? PlanOuterEdge(bool alongX, bool leading, Rectangle area, DesktopSnap.Target[] references)
        {
            int extent = Span(Bounds, alongX);
            int anchor = leading ? Far(Bounds, alongX) : Near(Bounds, alongX);
            int minimum = 1;
            int maximum = leading ? anchor - Near(area, alongX) : Far(area, alongX) - anchor;
            foreach (Pane pane in Panes)
            {
                int size = Span(pane.Card, alongX);
                int minSize = Math.Min(size, alongX ? pane.MinimumWidth : pane.MinimumHeight);
                minimum = Math.Max(minimum, CeilingRatio(extent, minSize, size));
                maximum = Math.Min(maximum, (int)((long)extent * Math.Max(size, pane.MaximumSize) / size));
            }
            foreach (Join join in Joins)
            {
                if (join.AlongX != alongX)
                {
                    int span = join.To - join.From;
                    minimum = Math.Max(minimum, CeilingRatio(extent, Math.Min(span, ContactMinimum(Panes[0].Scale)), span));
                }
            }

            int at = leading ? Near(Bounds, alongX) : Far(Bounds, alongX);
            int direction = leading ? -1 : 1;
            int snapDistance = DesktopSnap.SnapDistance(Panes[0].Scale);
            var aligned = new List<int>();
            AddEdgeAlignments(aligned, area, alongX, leading);
            var sizeStops = new List<SizeStop>();
            foreach (var reference in references)
            {
                AddEdgeAlignments(aligned, reference.Card, alongX, leading);
                AddReferenceSizes(sizeStops, null, Bounds, reference, alongX, leading, direction);
            }

            return AxisDrag.Create(Math.Min(minimum, extent) - extent, Math.Max(maximum, extent) - extent,
                (_, value, delta) =>
                {
                    // Round shared coordinates from the fixed edge. Opposite ties must not turn
                    // a pane at its minimum size into a pane one pixel smaller.
                    int distance = Math.Abs(value - anchor);
                    int scaled = (int)(((long)distance * (extent + delta) + extent / 2) / extent);
                    return leading ? anchor - scaled : anchor + scaled;
                }, aligned.Select(position => direction * (position - at)), snapDistance, sizeStops, direction);
        }

        private AxisDrag? PlanDivider(Pane pane, bool alongX, bool leading, int at, Rectangle area, bool localDivider,
            DesktopSnap.Target[] references)
        {
            var starts = new HashSet<IntPtr>();
            var ends = new HashSet<IntPtr>();
            (leading ? starts : ends).Add(pane.Handle);
            int from = Near(pane.Card, !alongX);
            int to = Far(pane.Card, !alongX);

            // Linked drags follow collinear joins through a junction. A local drag stops
            // at an endpoint unless one of its panes actually spans both sides.
            bool expanded;
            do
            {
                expanded = false;
                foreach (Join join in Joins)
                {
                    int overlap = Math.Min(join.To, to) - Math.Max(join.From, from);
                    if (join.AlongX != alongX || join.At != at || overlap < (localDivider ? 1 : 0))
                        continue;
                    expanded |= ends.Add(join.First);
                    expanded |= starts.Add(join.Last);
                }
                foreach (Pane member in Panes)
                {
                    if (!starts.Contains(member.Handle) && !ends.Contains(member.Handle))
                        continue;
                    from = Math.Min(from, Near(member.Card, !alongX));
                    to = Math.Max(to, Far(member.Card, !alongX));
                }
            } while (expanded);

            int minimum = Math.Min(0, Near(area, alongX) - at);
            int maximum = Math.Max(0, Far(area, alongX) - at);
            foreach (Pane member in Panes)
            {
                bool startMoves = starts.Contains(member.Handle);
                bool endMoves = ends.Contains(member.Handle);
                if (!startMoves && !endMoves)
                    continue;
                if (member.Locked)
                    // A locked continuation blocks the whole line, but may be outside the grabbed segment.
                    return localDivider ? null : PlanDivider(pane, alongX, leading, at, area, localDivider: true, references: references);

                int start = Near(member.Card, alongX);
                int end = Far(member.Card, alongX);
                int minSize = Math.Min(end - start, alongX ? member.MinimumWidth : member.MinimumHeight);
                Constrain(end, endMoves, start, startMoves, minSize);
                Constrain(start + Math.Max(member.MaximumSize, end - start), startMoves, end, endMoves, 0);
            }

            bool rectangular = IsRectangle;
            for (int i = 0; i < Panes.Length; i++)
            {
                Pane a = Panes[i];
                for (int j = i + 1; j < Panes.Length; j++)
                {
                    Pane b = Panes[j];
                    int cross = Overlap(a.Card, b.Card, !alongX);
                    int parallel = Overlap(a.Card, b.Card, alongX);
                    // A shared divider can transfer side contact to the pane growing on its other side.
                    // Keep the existing contact only when there is no pane to take over that span.
                    if (!rectangular && cross == 0 && parallel >= ContactMinimum(a.Scale) &&
                        !KeepsSideContact(a, b) && !KeepsSideContact(b, a))
                    {
                        int minContact = ContactMinimum(a.Scale);
                        Constrain(Far(a.Card, alongX), ends.Contains(a.Handle), Near(b.Card, alongX), starts.Contains(b.Handle), minContact);
                        Constrain(Far(b.Card, alongX), ends.Contains(b.Handle), Near(a.Card, alongX), starts.Contains(a.Handle), minContact);
                    }
                    if (cross <= 0 || parallel > 0)
                        continue;
                    if (Far(a.Card, alongX) <= Near(b.Card, alongX))
                        Constrain(Near(b.Card, alongX), starts.Contains(b.Handle), Far(a.Card, alongX), ends.Contains(a.Handle), 0);
                    else
                        Constrain(Near(a.Card, alongX), starts.Contains(a.Handle), Far(b.Card, alongX), ends.Contains(b.Handle), 0);
                }
            }

            var alignmentPositions = new List<int>();
            AddEdgeAlignments(alignmentPositions, area, alongX, leading);
            if (!localDivider)
                foreach (var join in Joins)
                    if (join.AlongX == alongX && join.At != at && (join.From == to || join.To == from))
                        alignmentPositions.Add(join.At);

            bool sharedEdge = Joins.Any(join => join.AlongX == alongX && join.At == at &&
                (leading ? join.Last : join.First) == pane.Handle);
            // A local seam ignores the other segments of its own group. It can
            // still align with stationary windows outside that group.
            if (!sharedEdge || !localDivider)
            {
                // Exposed edges and linked dividers can align with stationary edges across the desktop.
                var movingSide = leading ? starts : ends;
                var facingSide = leading ? ends : starts;
                foreach (var member in Panes)
                {
                    if (member.Handle == pane.Handle)
                        continue;
                    AddEdgeAlignments(alignmentPositions, member.Card, alongX, leading,
                        sameSide: !movingSide.Contains(member.Handle), facingSide: !facingSide.Contains(member.Handle));
                }
            }
            foreach (var reference in references)
                AddEdgeAlignments(alignmentPositions, reference.Card, alongX, leading);

            int snapDistance = DesktopSnap.SnapDistance(pane.Scale);
            var sizeStops = new List<SizeStop>();
            var stationary = Panes.Where(member => !starts.Contains(member.Handle) && !ends.Contains(member.Handle))
                .Select(member => new DesktopSnap.Target(member.Handle, member.Card)).Concat(references).ToArray();
            foreach (var join in Joins)
            {
                if (join.AlongX != alongX || join.At != at || !ends.Contains(join.First) || !starts.Contains(join.Last) ||
                    starts.Contains(join.First) || ends.Contains(join.Last))
                    continue;

                var first = Panes.First(member => member.Handle == join.First);
                var last = Panes.First(member => member.Handle == join.Last);
                int start = Near(first.Card, alongX);
                int span = Far(last.Card, alongX) - start;
                int delta = start + DesktopSnap.HalfSize(span) - at;
                int? alternate = span % 2 != 0 ? delta - 1 : null;
                // A minimum size can leave only the other rounding of an odd split reachable.
                if (delta > maximum && alternate is int reachable)
                {
                    delta = reachable;
                    alternate = null;
                }
                if (delta < minimum || delta > maximum)
                    continue;

                var moving = leading ? last.Handle : first.Handle;
                var partner = leading ? first.Handle : last.Handle;
                var edges = SizeEdges(alongX);
                sizeStops.Add(new SizeStop(delta, new SizeGuide(moving, partner, edges, DesktopSnap.SizeMatch.Equal),
                    AlternateDelta: alternate));

                // Compare the total span so an odd-pixel split uses one stop from either side.
                foreach (var reference in stationary)
                {
                    if (Span(reference.Card, alongX) == span)
                        sizeStops.Add(new SizeStop(delta, new SizeGuide(moving, reference.Handle, edges, DesktopSnap.SizeMatch.Half),
                            reference.Card, partner, alternate));
                }
            }
            // A local seam ignores the neighboring segments' own dividers. Its size
            // can still match a separate window, or the full span across a joined pair.
            foreach (var reference in sharedEdge ? references : stationary)
            {
                bool hasPairStop = sizeStops.Any(stop => stop.Companion is not null &&
                    stop.Guide.Moving == pane.Handle && stop.Guide.Reference == reference.Handle);
                AddReferenceSizes(sizeStops, pane.Handle, pane.Card, reference, alongX, leading, 1, includeHalf: !hasPairStop);
            }

            return AxisDrag.Create(minimum, maximum, (member, value, delta) =>
            {
                bool moving = value == Near(member.Card, alongX) ? starts.Contains(member.Handle) : ends.Contains(member.Handle);
                return moving ? value + delta : value;
            }, aligned: alignmentPositions.Select(position => position - at), snapDistance: snapDistance, sizes: sizeStops);

            void Constrain(int end, bool endMoves, int start, bool startMoves, int gap)
            {
                if (endMoves == startMoves)
                    return;
                int slack = end - start - gap;
                if (endMoves)
                    minimum = Math.Max(minimum, -slack);
                else
                    maximum = Math.Min(maximum, slack);
            }

            bool KeepsSideContact(Pane resizing, Pane neighbor)
            {
                if (starts.Contains(neighbor.Handle) || ends.Contains(neighbor.Handle) ||
                    !starts.Contains(resizing.Handle) && !ends.Contains(resizing.Handle))
                    return false;

                bool grabStarts = starts.Contains(resizing.Handle);
                var adjacent = grabStarts ? ends : starts;
                int minContact = ContactMinimum(resizing.Scale);
                foreach (var partner in Panes)
                {
                    if (!adjacent.Contains(partner.Handle) || Overlap(partner.Card, neighbor.Card, !alongX) != 0)
                        continue;
                    int unionStart = Math.Min(Near(resizing.Card, alongX), Near(partner.Card, alongX));
                    int unionEnd = Math.Max(Far(resizing.Card, alongX), Far(partner.Card, alongX));
                    if (Math.Min(unionEnd, Far(neighbor.Card, alongX)) - Math.Max(unionStart, Near(neighbor.Card, alongX)) >= 2 * minContact)
                        return true;
                }
                return false;
            }
        }
    }

    private static void AddEdgeAlignments(List<int> aligned, Rectangle reference, bool alongX, bool leading,
        bool sameSide = true, bool facingSide = true)
    {
        if (sameSide)
            aligned.Add(leading ? Near(reference, alongX) : Far(reference, alongX));
        if (facingSide)
            aligned.Add(leading ? Far(reference, alongX) : Near(reference, alongX));
    }

    private static ResizeEdge SizeEdges(bool alongX) =>
        alongX ? ResizeEdge.Left | ResizeEdge.Right : ResizeEdge.Top | ResizeEdge.Bottom;

    private static void AddReferenceSizes(List<SizeStop> stops, IntPtr? moving, Rectangle card, DesktopSnap.Target reference,
        bool alongX, bool leading, int direction, bool includeHalf = true)
    {
        int targetSize = Span(reference.Card, alongX);
        int currentSize = Span(card, alongX);
        int sign = direction * (leading ? -1 : 1);
        Consider(targetSize, DesktopSnap.SizeMatch.Equal);
        if (includeHalf)
            Consider(DesktopSnap.HalfSize(targetSize), DesktopSnap.SizeMatch.Half,
                targetSize % 2 != 0 ? targetSize / 2 : null);

        void Consider(int size, DesktopSnap.SizeMatch match, int? alternate = null)
        {
            stops.Add(new SizeStop(sign * (size - currentSize),
                new SizeGuide(moving, reference.Handle, SizeEdges(alongX), match), reference.Card,
                AlternateDelta: alternate is int rounded ? sign * (rounded - currentSize) : null));
        }
    }

    internal sealed class AxisDrag(int minimum, int maximum, Func<Pane, int, int, int> map, int direction,
        HashSet<int> aligned, int snapDistance, SizeStop[] sizes)
    {
        private int? heldAlignment;
        public int Minimum => minimum;
        public int Maximum => maximum;

        public static AxisDrag? Create(int minimum, int maximum, Func<Pane, int, int, int> map,
            IEnumerable<int> aligned, int snapDistance, List<SizeStop> sizes, int direction = 1)
        {
            if (minimum >= 0 && maximum <= 0)
                return null;
            var sizeStops = sizes.Where(stop => InRange(stop.Delta) ||
                stop.AlternateDelta is int alternate && InRange(alternate)).ToArray();
            var stops = aligned.Where(InRange).ToHashSet();
            return new AxisDrag(Math.Min(0, minimum), Math.Max(0, maximum), map, direction, stops, snapDistance, sizeStops);

            bool InRange(int delta) => delta >= minimum && delta <= maximum;
        }

        public void AddSizeGuides(int delta, int other, Resize resize, bool horizontally, List<SizeGuide> guides)
        {
            foreach (var size in sizes)
                if ((size.Delta == delta || size.AlternateDelta == delta) &&
                    resize.HasNearbyReference(size, delta, other, horizontally, snapDistance))
                    guides.Add(size.Guide);
        }

        public int Limit(int delta, (int Minimum, int Maximum)? range)
        {
            var (low, high) = range ?? (minimum, maximum);
            return Math.Clamp(direction * delta, low, high);
        }

        public int Snap(int delta, (int Minimum, int Maximum)? range, int other, Resize resize, bool horizontally,
            bool includeSizes = true)
        {
            int position = direction * delta;
            var (low, high) = range ?? (minimum, maximum);
            if (heldAlignment is int held && held >= low && held <= high &&
                Math.Abs(position - held) <= DesktopSnap.ReleaseDistance(snapDistance) &&
                IsAlignment(held, other, resize, horizontally, includeSizes, range))
                return held;

            int clamped = Math.Clamp(position, low, high);
            // A collision can keep the edge on the snap line past the pointer's release distance.
            if (position != clamped && IsAlignment(clamped, other, resize, horizontally, includeSizes, range))
                return clamped;

            int distance = snapDistance + 1;
            int best = clamped;
            foreach (int candidate in aligned)
            {
                int offset = Math.Abs(position - candidate);
                if (candidate < low || candidate > high || offset >= distance)
                    continue;
                best = candidate;
                distance = offset;
            }
            if (includeSizes)
            {
                foreach (var size in sizes)
                {
                    int offset = Math.Abs(position - size.Delta);
                    if (size.Delta < low || size.Delta > high || offset >= distance ||
                        DesktopSnap.HasAdjacentEdge(aligned, size.Delta, low, high) ||
                        !resize.HasNearbyReference(size, size.Delta, other, horizontally, snapDistance))
                        continue;
                    best = size.Delta;
                    distance = offset;
                }
            }
            return best;
        }

        public bool IsAlignment(int delta, int other, Resize resize, bool horizontally, bool includeSizes = true,
            (int Minimum, int Maximum)? range = null)
        {
            if (aligned.Contains(delta))
                return true;
            var (low, high) = range ?? (minimum, maximum);
            if (!includeSizes || DesktopSnap.HasAdjacentEdge(aligned, delta, low, high))
                return false;
            foreach (var size in sizes)
                if (size.Delta == delta && resize.HasNearbyReference(size, delta, other, horizontally, snapDistance))
                    return true;
            return false;
        }

        public void HoldAlignment(int delta, int other, Resize resize, bool horizontally, (int Minimum, int Maximum)? range) =>
            heldAlignment = IsAlignment(delta, other, resize, horizontally, range: range) ? delta : null;

        public int At(Pane pane, int coordinate, int delta) => map(pane, coordinate, delta);
    }

    public sealed class Resize
    {
        public Group Group { get; }
        public ResizeEdge Edges { get; }
        private readonly AxisDrag? across;
        private readonly AxisDrag? down;
        private readonly Dictionary<IntPtr, Pane> members;
        private readonly Rectangle[] obstacles;
        private readonly (int Minimum, int Maximum) horizontalRange;
        private readonly (int Minimum, int Maximum) verticalRange;
        private readonly long tiledArea;
        private (bool KeepX, int Stop)? cornerContact;
        private (int X, int Y) appliedDelta;

        internal Resize(Group group, ResizeEdge x, ResizeEdge y, AxisDrag? across, AxisDrag? down,
            DesktopSnap.Target[] otherWindows, bool preserveTiling)
        {
            Group = group;
            this.across = across;
            this.down = down;
            members = group.Panes.ToDictionary(pane => pane.Handle);
            tiledArea = preserveTiling ? (long)group.Bounds.Width * group.Bounds.Height : 0;
            // Already overlapping windows can supply alignment lines while the overlap is adjusted.
            obstacles = otherWindows.Select(target => target.Card)
                .Where(rect => !group.Panes.Any(pane => rect.IntersectsWith(pane.Card))).ToArray();
            horizontalRange = StraightRange(across, horizontally: true);
            verticalRange = StraightRange(down, horizontally: false);
            Edges = (CanMoveAxis(across, horizontalRange, verticalRange, horizontally: true) ? x : ResizeEdge.None) |
                (CanMoveAxis(down, verticalRange, horizontalRange, horizontally: false) ? y : ResizeEdge.None);
            RecordDelta(0, 0);
        }

        public Rectangle[] Move(int dx, int dy)
        {
            bool horizontal = (Edges & (ResizeEdge.Left | ResizeEdge.Right)) != 0;
            bool vertical = (Edges & (ResizeEdge.Top | ResizeEdge.Bottom)) != 0;
            (int Minimum, int Maximum)? xLimit = !vertical || dy == 0 ? horizontalRange : null;
            (int Minimum, int Maximum)? yLimit = !horizontal || dx == 0 ? verticalRange : null;
            int rawY = vertical ? down!.Limit(dy, yLimit) : 0;
            int x = horizontal ? across!.Snap(dx, xLimit, rawY, this, horizontally: true) : 0;
            int y = vertical ? down!.Snap(dy, yLimit, x, this, horizontally: false) : 0;
            if (horizontal && y != rawY)
            {
                int revisedX = across!.Snap(dx, xLimit, y, this, horizontally: true);
                if (revisedX != x && !down!.IsAlignment(y, revisedX, this, horizontally: false, range: yLimit))
                {
                    // Two size stops can conflict at the limit of their reference ranges.
                    // Prefer the vertical comparison with a compatible horizontal edge.
                    revisedX = across.Snap(dx, xLimit, y, this, horizontally: true, includeSizes: false);
                    y = down.Snap(dy, yLimit, revisedX, this, horizontally: false);
                }
                x = revisedX;
            }
            var moved = new Rectangle[Group.Panes.Length];
            if (x == 0 || y == 0)
            {
                x = Math.Clamp(x, horizontalRange.Minimum, horizontalRange.Maximum);
                y = Math.Clamp(y, verticalRange.Minimum, verticalRange.Maximum);
                cornerContact = null;
                RecordDelta(x, y);
                WriteBounds(moved, x, y);
                return moved;
            }

            WriteBounds(moved, x, y);
            if (Fits(moved))
            {
                cornerContact = null;
                RecordDelta(x, y);
                return moved;
            }

            // Try sliding along each side from a legal single-axis position. Keep the
            // current contact when it still applies so the corner cannot jitter between faces.
            int keptX = Math.Clamp(x, horizontalRange.Minimum, horizontalRange.Maximum);
            int keptY = Math.Clamp(y, verticalRange.Minimum, verticalRange.Maximum);
            int limitedY = FitCornerAxis(moved, y, keptX, horizontally: false);
            int limitedX = FitCornerAxis(moved, x, keptY, horizontally: true);
            bool keepX = cornerContact switch
            {
                { KeepX: true } held when held.Stop == limitedY && keptX == x => true,
                { KeepX: false } held when held.Stop == limitedX && keptY == y => false,
                _ => Math.Abs(x - keptX) + Math.Abs(y - limitedY) <= Math.Abs(x - limitedX) + Math.Abs(y - keptY)
            };
            cornerContact = (keepX, keepX ? limitedY : limitedX);
            RecordDelta(keepX ? keptX : limitedX, keepX ? limitedY : keptY);
            WriteBounds(moved, appliedDelta.X, appliedDelta.Y);
            return moved;
        }

        public void AddSizeGuides(List<SizeGuide> guides)
        {
            if ((Edges & (ResizeEdge.Left | ResizeEdge.Right)) != 0)
                across!.AddSizeGuides(appliedDelta.X, appliedDelta.Y, this, horizontally: true, guides);
            if ((Edges & (ResizeEdge.Top | ResizeEdge.Bottom)) != 0)
                down!.AddSizeGuides(appliedDelta.Y, appliedDelta.X, this, horizontally: false, guides);
        }

        private void RecordDelta(int x, int y)
        {
            appliedDelta = (x, y);
            across?.HoldAlignment(x, y, this, horizontally: true, range: y == 0 ? horizontalRange : null);
            down?.HoldAlignment(y, x, this, horizontally: false, range: x == 0 ? verticalRange : null);
        }

        internal bool HasNearbyReference(SizeStop stop, int delta, int other, bool horizontally, int snapDistance)
        {
            if (stop.ReferenceCard is not { } reference)
                return true;

            int x = horizontally ? delta : other;
            int y = horizontally ? other : delta;
            if (members.TryGetValue(stop.Guide.Reference, out var member))
                reference = PaneBoundsAt(member, x, y);

            Rectangle moving;
            if (stop.Guide.Moving is { } handle)
            {
                moving = PaneBoundsAt(members[handle], x, y);
            }
            else
            {
                var panes = Group.Panes;
                moving = PaneBoundsAt(panes[0], x, y);
                for (int i = 1; i < panes.Length; i++)
                    moving = Rectangle.Union(moving, PaneBoundsAt(panes[i], x, y));
            }
            return DesktopSnap.IsWithinSizeRange(moving, reference, snapDistance) &&
                (stop.Companion is not { } partner ||
                    DesktopSnap.IsWithinSizeRange(PaneBoundsAt(members[partner], x, y), reference, snapDistance));
        }

        public Rectangle?[] ResizeEnvelopes()
        {
            // The extrema include every pane position without changing the current snap state.
            // A pane that can only shrink still uses its original rectangle as its envelope.
            var panes = Group.Panes;
            var envelopes = new Rectangle?[panes.Length];
            bool horizontal = (Edges & (ResizeEdge.Left | ResizeEdge.Right)) != 0;
            bool vertical = (Edges & (ResizeEdge.Top | ResizeEdge.Bottom)) != 0;
            (int Minimum, int Maximum) x = !horizontal ? (0, 0) : vertical ? (across!.Minimum, across.Maximum) : horizontalRange;
            (int Minimum, int Maximum) y = !vertical ? (0, 0) : horizontal ? (down!.Minimum, down.Maximum) : verticalRange;
            for (int i = 0; i < panes.Length; i++)
            {
                var first = PaneBoundsAt(panes[i], x.Minimum, y.Minimum);
                var last = PaneBoundsAt(panes[i], x.Maximum, y.Maximum);
                if (first != last)
                    envelopes[i] = Rectangle.Union(first, last);
            }
            return envelopes;
        }

        private (int Minimum, int Maximum) StraightRange(AxisDrag? axis, bool horizontally)
        {
            if (axis is null)
                return (0, 0);
            return (LimitToObstacle(axis.Minimum, horizontally), LimitToObstacle(axis.Maximum, horizontally));
        }

        private bool CanMoveAxis(AxisDrag? axis, (int Minimum, int Maximum) range,
            (int Minimum, int Maximum) cross, bool horizontally)
        {
            if (axis is null)
                return false;
            if (range != (0, 0))
                return true;

            // A corner may still move in this direction after the other edge clears a neighbor.
            return cross.Minimum != 0 && HasRoomAt(cross.Minimum) || cross.Maximum != 0 && HasRoomAt(cross.Maximum);

            bool HasRoomAt(int other)
            {
                return axis.Minimum < 0 && !HitsObstacleAt(horizontally ? -1 : other, horizontally ? other : -1) ||
                    axis.Maximum > 0 && !HitsObstacleAt(horizontally ? 1 : other, horizontally ? other : 1);
            }
        }

        private int LimitToObstacle(int delta, bool horizontally)
        {
            if (delta == 0 || obstacles.Length == 0)
                return delta;
            int direction = Math.Sign(delta);
            int low = 0, high = Math.Abs(delta);
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                int shift = mid * direction;
                if (HitsObstacleAt(horizontally ? shift : 0, horizontally ? 0 : shift))
                    high = mid - 1;
                else
                    low = mid;
            }
            return low * direction;
        }

        private int FitCornerAxis(Rectangle[] buffer, int delta, int other, bool horizontally)
        {
            int direction = Math.Sign(delta);
            int low = 0, high = Math.Abs(delta);
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                int step = mid * direction;
                WriteBounds(buffer, horizontally ? step : other, horizontally ? other : step);
                if (Fits(buffer))
                    low = mid;
                else
                    high = mid - 1;
            }
            return low * direction;
        }

        private bool HitsObstacleAt(int x, int y)
        {
            foreach (var pane in Group.Panes)
                if (HitsObstacle(PaneBoundsAt(pane, x, y)))
                    return true;
            return false;
        }

        private bool HitsObstacle(Rectangle bounds)
        {
            foreach (var obstacle in obstacles)
                if (bounds.IntersectsWith(obstacle))
                    return true;
            return false;
        }

        private bool Fits(Rectangle[] bounds)
        {
            if (obstacles.Length > 0)
                foreach (var candidate in bounds)
                    if (HitsObstacle(candidate))
                        return false;

            long area = 0;
            for (int i = 0; i < bounds.Length; i++)
            {
                area += (long)bounds[i].Width * bounds[i].Height;
                for (int j = i + 1; j < bounds.Length; j++)
                {
                    if (bounds[i].IntersectsWith(bounds[j]) && !Group.Panes[i].Card.IntersectsWith(Group.Panes[j].Card))
                        return false;
                }
            }
            // An interior junction can slide along a single local seam. A diagonal
            // move is only valid when its two seams still fill the original rectangle.
            return tiledArea == 0 || area == tiledArea;
        }

        private void WriteBounds(Rectangle[] bounds, int x, int y)
        {
            var panes = Group.Panes;
            for (int i = 0; i < panes.Length; i++)
                bounds[i] = PaneBoundsAt(panes[i], x, y);
        }

        private Rectangle PaneBoundsAt(Pane pane, int x, int y) => Rectangle.FromLTRB(
            across?.At(pane, pane.Card.Left, x) ?? pane.Card.Left, down?.At(pane, pane.Card.Top, y) ?? pane.Card.Top,
            across?.At(pane, pane.Card.Right, x) ?? pane.Card.Right, down?.At(pane, pane.Card.Bottom, y) ?? pane.Card.Bottom);
    }

    public static void AlignNearJoins(Pane[] panes, Func<IntPtr, bool>? canAdjust)
    {
        for (int i = 0; i < panes.Length; i++)
        {
            for (int j = i + 1; j < panes.Length; j++)
            {
                if (panes[i].Scale != panes[j].Scale)
                    continue;
                AlignPair(i, j, alongX: true);
                AlignPair(i, j, alongX: false);
            }
        }

        void AlignPair(int first, int last, bool alongX)
        {
            if (Near(panes[first].Card, alongX) > Near(panes[last].Card, alongX))
                (first, last) = (last, first);
            var a = panes[first];
            var b = panes[last];
            int end = Far(a.Card, alongX);
            int start = Near(b.Card, alongX);
            if (Math.Abs(end - start) != 1 || Overlap(a.Card, b.Card, !alongX) < ContactMinimum(a.Scale))
                return;

            // Adjust just the shared edge, preserving the two ends of the combined span.
            if (!TryAlignEdge(first, alongX, leading: false, start))
                TryAlignEdge(last, alongX, leading: true, end);
        }

        bool TryAlignEdge(int index, bool alongX, bool leading, int at)
        {
            var pane = panes[index];
            if (pane.Locked || canAdjust?.Invoke(pane.Handle) == false)
                return false;

            var card = pane.Card;
            var adjusted = alongX
                ? Rectangle.FromLTRB(leading ? at : card.Left, card.Top, leading ? card.Right : at, card.Bottom)
                : Rectangle.FromLTRB(card.Left, leading ? at : card.Top, card.Right, leading ? card.Bottom : at);
            int size = Span(adjusted, alongX);
            int oldSize = Span(card, alongX);
            int minimum = alongX ? pane.MinimumWidth : pane.MinimumHeight;
            if (size < Math.Min(minimum, oldSize) || size > Math.Max(pane.MaximumSize, oldSize))
                return false;

            var next = pane with { Card = adjusted };
            foreach (var other in panes)
            {
                if (other.Handle == pane.Handle)
                    continue;
                if (IntersectionArea(adjusted, other.Card) > IntersectionArea(card, other.Card) ||
                    pane.Scale == other.Scale && FindJoin(pane, other) is not null && FindJoin(next, other) is null)
                    return false;
            }
            panes[index] = next;
            return true;
        }
    }

    private static long IntersectionArea(Rectangle a, Rectangle b) =>
        (long)Math.Max(0, Overlap(a, b, true)) * Math.Max(0, Overlap(a, b, false));

    public static IEnumerable<Group> FindGroups(Pane[] panes)
    {
        int[] roots = Enumerable.Range(0, panes.Length).ToArray();
        var joins = new List<(int First, Join Join)>();
        for (int i = 0; i < panes.Length; i++)
        {
            for (int j = i + 1; j < panes.Length; j++)
            {
                if (panes[i].Scale != panes[j].Scale || FindJoin(panes[i], panes[j]) is not { } join)
                    continue;
                roots[Root(j)] = Root(i);
                joins.Add((i, join));
            }
        }

        foreach (var group in Enumerable.Range(0, panes.Length).GroupBy(Root))
        {
            Pane[] members = group.Select(i => panes[i]).ToArray();
            if (members.Length > 1 && !HasOverlap(members))
                yield return new Group(members, joins.Where(item => Root(item.First) == group.Key).Select(item => item.Join).ToArray());
        }

        int Root(int i)
        {
            while (roots[i] != i)
                i = roots[i];
            return i;
        }
    }

    private static bool HasOverlap(Pane[] panes)
    {
        for (int i = 0; i < panes.Length; i++)
            for (int j = i + 1; j < panes.Length; j++)
                if (panes[i].Card.IntersectsWith(panes[j].Card))
                    return true;
        return false;
    }

    private static Join? FindJoin(Pane a, Pane b)
    {
        Rectangle p = a.Card;
        Rectangle q = b.Card;
        int minimum = ContactMinimum(a.Scale);
        if ((p.Right == q.Left || q.Right == p.Left) && Overlap(p, q, false) >= minimum)
            return p.Right == q.Left ? Create(a, b, true) : Create(b, a, true);
        if ((p.Bottom == q.Top || q.Bottom == p.Top) && Overlap(p, q, true) >= minimum)
            return p.Bottom == q.Top ? Create(a, b, false) : Create(b, a, false);
        return null;

        static Join Create(Pane first, Pane last, bool alongX) => new(first.Handle, last.Handle, alongX,
            Far(first.Card, alongX), Math.Max(Near(first.Card, !alongX), Near(last.Card, !alongX)),
            Math.Min(Far(first.Card, !alongX), Far(last.Card, !alongX)));
    }

    private static int ContactMinimum(double scale) => (int)Math.Ceiling(2 * scale);
    private static int CeilingRatio(int value, int numerator, int denominator) =>
        (int)(((long)value * numerator + denominator - 1) / denominator);
    private static int Near(Rectangle rect, bool alongX) => alongX ? rect.Left : rect.Top;
    private static int Far(Rectangle rect, bool alongX) => alongX ? rect.Right : rect.Bottom;
    private static int Span(Rectangle rect, bool alongX) => alongX ? rect.Width : rect.Height;
    private static int Overlap(Rectangle a, Rectangle b, bool alongX) =>
        Math.Min(Far(a, alongX), Far(b, alongX)) - Math.Max(Near(a, alongX), Near(b, alongX));
}
