using System;
using System.Collections.Generic;
using System.Drawing;

namespace HanLin.ToDo;

internal static class DesktopSnap
{
    [Flags]
    public enum SizeMatch { None = 0, Equal = 1, Half = 2 }

    public readonly record struct Target(IntPtr Handle, Rectangle Card);
    public readonly record struct Guide(IntPtr Target, ResizeEdge MovingEdges, ResizeEdge ReferenceEdges, SizeMatch Size);
    public readonly record struct Match(Guide Guide, int Offset);

    public static int SnapDistance(double scale) => Math.Max(1, (int)Math.Round(8 * scale));
    public static int ReleaseDistance(int snapDistance) => snapDistance * 2;
    public static int HalfSize(int size) => (size + 1) / 2;
    public static bool IsWithinSizeRange(Rectangle card, Rectangle reference, int threshold) =>
        Distance(card, reference) <= threshold * 7;

    public static bool HasAdjacentEdge(IReadOnlySet<int> edges, int position, int minimum, int maximum) =>
        (position > minimum && edges.Contains(position - 1)) || (position < maximum && edges.Contains(position + 1));

    public static SizeMatch MatchingSize(int size, int reference) => size == reference ? SizeMatch.Equal
        : Math.Abs(2L * size - reference) <= 1 ? SizeMatch.Half : SizeMatch.None;

    public static Match? Find(Rectangle card, Rectangle area, ResizeEdge resizeEdges, bool horizontal,
        int minimumSize, int maximumSize, int threshold, Guide? active, IReadOnlyList<Target> targets)
    {
        ResizeEdge first = horizontal ? ResizeEdge.Left : ResizeEdge.Top;
        ResizeEdge last = horizontal ? ResizeEdge.Right : ResizeEdge.Bottom;
        ResizeEdge axis = first | last;
        bool moving = resizeEdges == ResizeEdge.None;
        ResizeEdge resizing = resizeEdges & axis;
        if (!moving && resizing == ResizeEdge.None)
            return null;

        int start = horizontal ? card.Left : card.Top;
        int end = horizontal ? card.Right : card.Bottom;
        int areaStart = horizontal ? area.Left : area.Top;
        int areaEnd = horizontal ? area.Right : area.Bottom;
        (int minimum, int maximum) = moving ? (areaStart - start, areaEnd - end)
            : resizing == first ? (Math.Max(areaStart, end - maximumSize) - start, end - minimumSize - start)
            : (start + minimumSize - end, Math.Min(areaEnd, start + maximumSize) - end);

        // Edge alignment follows the entire line. Only size comparisons need a nearby window.
        int release = ReleaseDistance(threshold);
        int sizeRange = threshold * 7;
        int bestDistance = int.MaxValue;
        int bestGap = int.MaxValue;
        Match? best = null;
        Match? held = null;
        HashSet<int>? edgeOffsets = null;
        foreach (var target in targets)
        {
            var reference = target.Card;
            int otherStart = horizontal ? reference.Left : reference.Top;
            int otherEnd = horizontal ? reference.Right : reference.Bottom;
            int gap = Distance(card, reference);
            int sizeLimit = active?.Target == target.Handle ? sizeRange + threshold : sizeRange;
            if (!moving && target.Handle != IntPtr.Zero && gap <= sizeLimit)
            {
                int size = otherEnd - otherStart;
                int currentSize = end - start;
                int half = HalfSize(size);
                int direction = resizing == first ? -1 : 1;
                Consider(axis, axis, (size - currentSize) * direction, SizeMatch.Equal);
                Consider(axis, axis, (half - currentSize) * direction, SizeMatch.Half);
            }
            if (moving || resizing == first)
            {
                Consider(first, first, otherStart - start);
                Consider(first, last, otherEnd - start);
            }
            if (moving || resizing == last)
            {
                Consider(last, first, otherStart - end);
                Consider(last, last, otherEnd - end);
            }
            if (held is not null)
                return held;

            void Consider(ResizeEdge edge, ResizeEdge referenceEdge, int offset, SizeMatch size = SizeMatch.None)
            {
                int distance = Math.Abs(offset);
                if (offset < minimum || offset > maximum || distance > release)
                    return;
                if (size != SizeMatch.None && HasAdjacentEdge(EdgeOffsets(), offset, minimum, maximum))
                    return;
                var guide = new Guide(target.Handle, edge, referenceEdge, size);
                if (active == guide)
                {
                    held = new Match(guide, offset);
                    return;
                }
                if ((size != SizeMatch.None && gap > sizeRange) || distance > threshold ||
                    distance > bestDistance || distance == bestDistance && gap >= bestGap)
                    return;
                best = new Match(guide, offset);
                bestDistance = distance;
                bestGap = gap;
            }
        }
        return best;

        HashSet<int> EdgeOffsets()
        {
            if (edgeOffsets is not null)
                return edgeOffsets;
            // A dimension stop one physical pixel away should not capture before a real edge.
            int at = resizing == first ? start : end;
            edgeOffsets = new HashSet<int>();
            foreach (var target in targets)
            {
                edgeOffsets.Add((horizontal ? target.Card.Left : target.Card.Top) - at);
                edgeOffsets.Add((horizontal ? target.Card.Right : target.Card.Bottom) - at);
            }
            return edgeOffsets;
        }
    }

    public static (ResizeEdge Moving, ResizeEdge Reference) AlignedEdges(Rectangle card, ResizeEdge edges,
        Rectangle reference)
    {
        ResizeEdge local = ResizeEdge.None, remote = ResizeEdge.None;
        Match(ResizeEdge.Left, card.Left, ResizeEdge.Left, reference.Left);
        Match(ResizeEdge.Left, card.Left, ResizeEdge.Right, reference.Right);
        Match(ResizeEdge.Right, card.Right, ResizeEdge.Left, reference.Left);
        Match(ResizeEdge.Right, card.Right, ResizeEdge.Right, reference.Right);
        Match(ResizeEdge.Top, card.Top, ResizeEdge.Top, reference.Top);
        Match(ResizeEdge.Top, card.Top, ResizeEdge.Bottom, reference.Bottom);
        Match(ResizeEdge.Bottom, card.Bottom, ResizeEdge.Top, reference.Top);
        Match(ResizeEdge.Bottom, card.Bottom, ResizeEdge.Bottom, reference.Bottom);
        return (local, remote);

        void Match(ResizeEdge moving, int at, ResizeEdge other, int otherAt)
        {
            if ((edges & moving) == 0 || at != otherAt)
                return;
            local |= moving;
            remote |= other;
        }
    }

    private static int Distance(Rectangle a, Rectangle b) =>
        Gap(a.Left, a.Right, b.Left, b.Right) + Gap(a.Top, a.Bottom, b.Top, b.Bottom);

    private static int Gap(int start, int end, int otherStart, int otherEnd) =>
        Math.Max(0, Math.Max(otherStart - end, start - otherEnd));
}
