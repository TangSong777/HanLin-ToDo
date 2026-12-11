using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Forms = System.Windows.Forms;

namespace HanLin.ToDo;

internal sealed class DisplayLayout
{
    internal readonly record struct Monitor(string Device, Rectangle Bounds, Rectangle WorkArea, int Dpi, bool Primary);

    private readonly Monitor[] monitors;
    public string Signature { get; }
    public string LegacySignature { get; }

    internal DisplayLayout(Monitor[] screens)
    {
        monitors = screens
            .OrderBy(screen => screen.Bounds.Left)
            .ThenBy(screen => screen.Bounds.Top)
            .ToArray();
        string geometry = string.Join("|", monitors.Select(screen => string.Join(",",
                screen.Bounds.Left, screen.Bounds.Top, screen.Bounds.Width, screen.Bounds.Height,
                screen.WorkArea.Left, screen.WorkArea.Top, screen.WorkArea.Width, screen.WorkArea.Height,
                screen.Primary ? 1 : 0)));
        LegacySignature = Hash(geometry);
        Signature = monitors.All(screen => screen.Dpi == 96)
            ? LegacySignature : Hash(geometry + ":" + string.Join(",", monitors.Select(screen => screen.Dpi)));
    }

    public static DisplayLayout Capture() => new(Forms.Screen.AllScreens.Select(screen =>
    {
        var bounds = screen.Bounds;
        var probe = new Forms.NativeWindow();
        int dpi;
        try
        {
            probe.CreateHandle(new Forms.CreateParams
            {
                ClassName = "STATIC", Style = unchecked((int)0x80000000),
                X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2,
                Width = 1, Height = 1
            });
            dpi = (int)Native.GetDpiForWindow(probe.Handle);
        }
        finally
        {
            probe.DestroyHandle();
        }
        if (dpi <= 0)
            dpi = 96;
        return new Monitor(screen.DeviceName, screen.Bounds, screen.WorkingArea, dpi, screen.Primary);
    }).ToArray());

    public bool MatchesCurrent(IntPtr window)
    {
        var screens = Forms.Screen.AllScreens;
        if (screens.Length != monitors.Length || screens.Any(screen => !monitors.Any(monitor =>
                monitor.Bounds == screen.Bounds && monitor.WorkArea == screen.WorkingArea && monitor.Primary == screen.Primary)))
            return false;
        if (window == IntPtr.Zero)
            return Capture().Signature == Signature;
        var current = Forms.Screen.FromHandle(window);
        int dpi = (int)Native.GetDpiForWindow(window);
        return dpi <= 0 || monitors.Any(monitor => monitor.Bounds == current.Bounds && monitor.Dpi == dpi);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    public T? Remembered<T>(IReadOnlyDictionary<string, T>? layouts) where T : class =>
        layouts?.GetValueOrDefault(Signature) ?? layouts?.GetValueOrDefault(LegacySignature);

    public Dictionary<Guid, NotePlacement> RestoreDocked(
        IReadOnlyDictionary<Guid, NotePlacement> previousPositions,
        IReadOnlyDictionary<Guid, NotePlacement> remembered, DisplayLayout? previousLayout)
    {
        var source = (previousLayout ?? this).Measure(previousPositions);
        var result = new Dictionary<Guid, NotePlacement>();
        var panes = Panes(source);
        var groups = DesktopDock.FindGroups(panes).ToList();
        var joined = groups.SelectMany(group => group.Panes).Select(pane => pane.Handle).ToHashSet();
        groups.AddRange(panes.Where(pane => !joined.Contains(pane.Handle))
            .Select(pane => new DesktopDock.Group([pane], [])));
        foreach (var group in groups)
        {
            var members = group.Panes.Select(pane => source[pane.Handle.ToInt32() - 1]).ToArray();
            var saved = members.Where(member => remembered.ContainsKey(member.Id))
                .ToDictionary(member => member.Id, member => remembered[member.Id]);
            if (saved.Count == members.Length && HaveValidPlacements(saved))
            {
                foreach (var (id, placement) in saved)
                    result[id] = placement;
                continue;
            }

            // The main window supplies the anchor when it belongs to this group.
            var anchor = members.FirstOrDefault(member => member.Id == Guid.Empty);
            if (anchor.Placement is null)
                anchor = members.OrderBy(member => member.Frame.Top).ThenBy(member => member.Frame.Left).First();
            var preferred = remembered.GetValueOrDefault(anchor.Id);
            var previous = previousLayout?.ClosestMonitor(group.Bounds);
            Monitor target;
            if (preferred is not null)
            {
                target = ClosestMonitor(preferred.BoundsAt(preferred.Pixels?.Dpi ?? 96));
            }
            else if (previous is { } oldScreen)
            {
                target = monitors.FirstOrDefault(screen => screen.Device == oldScreen.Device);
                if (target.Device is null || (anchor.Id == Guid.Empty && oldScreen.Primary && !target.Primary))
                    target = PrimaryMonitor();
            }
            else
            {
                target = ClosestMonitor(group.Bounds);
            }

            var projected = FitGroup(group, members, anchor, preferred, target, previous);
            foreach (var (id, placement) in projected)
                result[id] = placement;
        }
        return result;
    }

    private bool HaveValidPlacements(Dictionary<Guid, NotePlacement> placements)
    {
        var restored = Measure(placements, useCurrentDpi: true);
        return restored.All(item => (item.Placement.Pixels is null || item.Placement.Pixels.Dpi == item.Dpi) &&
            monitors.Any(screen => screen.Dpi == item.Dpi && screen.WorkArea.Contains(item.Frame)));
    }

    private static Dictionary<Guid, NotePlacement> FitGroup(DesktopDock.Group group, Card[] members, Card anchor,
        NotePlacement? rememberedAnchor, Monitor target, Monitor? previous)
    {
        var bounds = group.Bounds;
        int shadow = DesktopSurface.ShadowPixels(target.Dpi / 96.0);
        var area = Rectangle.Inflate(target.WorkArea, -shadow, -shadow);
        if (area.Width <= 0 || area.Height <= 0)
            return [];
        double dpiRatio = (double)target.Dpi / anchor.Dpi;
        double scale = Math.Min(dpiRatio, Math.Min((double)area.Width / bounds.Width, (double)area.Height / bounds.Height));
        int width = Scale(bounds.Width);
        int height = Scale(bounds.Height);
        var anchorCard = group.Panes[Array.IndexOf(members, anchor)].Card;
        int x, y;
        if (rememberedAnchor is not null)
        {
            x = rememberedAnchor.Left + shadow - Scale(anchorCard.Left - bounds.Left);
            y = rememberedAnchor.Top + shadow - Scale(anchorCard.Top - bounds.Top);
        }
        else if (previous is { } old)
        {
            var oldArea = Rectangle.Inflate(old.WorkArea, -DesktopSurface.ShadowPixels(old.Dpi / 96.0),
                -DesktopSurface.ShadowPixels(old.Dpi / 96.0));
            x = FollowEdge(bounds.Left, bounds.Right, oldArea.Left, oldArea.Right, area.Left, area.Right, width, dpiRatio);
            y = FollowEdge(bounds.Top, bounds.Bottom, oldArea.Top, oldArea.Bottom, area.Top, area.Bottom, height, dpiRatio);
        }
        else
        {
            x = bounds.Left;
            y = bounds.Top;
        }
        x = Math.Clamp(x, area.Left, area.Right - width);
        y = Math.Clamp(y, area.Top, area.Bottom - height);

        var placements = new Dictionary<Guid, NotePlacement>(members.Length);
        for (int i = 0; i < members.Length; i++)
        {
            var card = group.Panes[i].Card;
            // Round shared coordinates once in the same coordinate system on both sides of every seam.
            var transformed = Rectangle.FromLTRB(
                x + Scale(card.Left - bounds.Left), y + Scale(card.Top - bounds.Top),
                x + Scale(card.Right - bounds.Left), y + Scale(card.Bottom - bounds.Top));
            if (transformed.Width <= 0 || transformed.Height <= 0)
                return [];
            placements[members[i].Id] = NotePlacement.FromBounds(Rectangle.Inflate(transformed, shadow, shadow),
                target.Dpi, members[i].Placement.Scale);
        }
        return placements;

        int Scale(int pixels) => (int)Math.Round(pixels * scale);
    }

    private static int FollowEdge(int start, int end, int oldStart, int oldEnd, int newStart, int newEnd, int size, double scale)
    {
        int near = start - oldStart, far = oldEnd - end;
        return near <= far
            ? newStart + (int)Math.Round(near * scale)
            : newEnd - size - (int)Math.Round(far * scale);
    }

    private Monitor PrimaryMonitor() => monitors.Any(screen => screen.Primary)
        ? monitors.First(screen => screen.Primary) : monitors[0];

    private Monitor ClosestMonitor(Rectangle area) => monitors
        .OrderByDescending(screen =>
        {
            var overlap = Rectangle.Intersect(screen.Bounds, area);
            return (long)overlap.Width * overlap.Height;
        })
        .ThenByDescending(screen => screen.Primary)
        .First();

    private readonly record struct Card(Guid Id, NotePlacement Placement, Rectangle Frame, int Dpi);

    private Card[] Measure(IReadOnlyDictionary<Guid, NotePlacement> positions, bool useCurrentDpi = false) =>
        positions.Select(entry =>
        {
            var (id, placement) = entry;
            var monitor = ClosestMonitor(placement.BoundsAt(placement.Pixels?.Dpi ?? 96));
            int dpi = !useCurrentDpi && placement.Pixels is { Dpi: > 0 } pixels ? pixels.Dpi : monitor.Dpi;
            return new Card(id, placement, placement.BoundsAt(dpi), dpi);
        }).ToArray();

    private static DesktopDock.Pane[] Panes(Card[] positions) =>
        positions.Select((item, index) =>
        {
            double scale = item.Dpi / 96.0;
            int shadow = DesktopSurface.ShadowPixels(scale);
            return new DesktopDock.Pane(new IntPtr(index + 1), Rectangle.Inflate(item.Frame, -shadow, -shadow),
                scale, 0, 0, 0, 0, false);
        }).Where(pane => pane.Card.Width > 0 && pane.Card.Height > 0).ToArray();

}
