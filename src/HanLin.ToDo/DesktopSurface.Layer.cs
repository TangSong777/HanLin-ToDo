using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle = System.Drawing.Rectangle;

namespace HanLin.ToDo;

internal sealed partial class DesktopSurface
{
    // Reserve transparent space before the HWND becomes visible so common seam
    // adjustments can keep the same WPF surface, including very short gestures.
    private const int ResizeReserve = 80;

    // Device pixels relative to the HWND. Keep this slot after a resize so mouse-up
    // never rebases the layered surface. A whole-window move carries the slot with it.
    private Native.Rect? viewportSlot;

    private bool TryGetDisplayedBounds(out Native.Rect bounds)
    {
        if (source is { IsDisposed: false } host && Native.GetWindowRect(host.Handle, out var frame))
        {
            bounds = DisplayedBounds(frame);
            return true;
        }
        bounds = default;
        return false;
    }

    private Native.Rect DisplayedBounds(Native.Rect host) => viewportSlot?.Translate(host.Left, host.Top) ?? host;

    private void SetViewportBounds(Native.Rect bounds, Native.Rect host, double scale)
    {
        viewportSlot = EqualBounds(bounds, host) ? null : bounds.Translate(-host.Left, -host.Top);
        viewport.SetSlot(viewportSlot is { } slot ? new Rect(slot.Left / scale, slot.Top / scale,
            slot.Width / scale, slot.Height / scale) : null);
    }

    private Native.Rect HostBoundsFor(Native.Rect host, Native.Rect target)
    {
        if (viewportSlot is null)
            return target;
        var content = DisplayedBounds(host);
        if (content.Width == target.Width && content.Height == target.Height)
            return host.Translate(target.Left - content.Left, target.Top - content.Top);
        return host.Contains(target) ? host : target;
    }

    private static Native.Rect ReserveLayerSpace(Native.Rect content, Rectangle workArea, double scale)
    {
        workArea = FrameArea(workArea, scale);
        int reserve = (int)Math.Round(ResizeReserve * scale);
        return new Native.Rect(Math.Max(workArea.Left, content.Left - reserve), Math.Max(workArea.Top, content.Top - reserve),
            Math.Min(workArea.Right, content.Right + reserve), Math.Min(workArea.Bottom, content.Bottom + reserve));
    }

    private bool PlaceDisplayedWindow(IntPtr window, Native.Rect host, Native.Rect target, bool compact = false,
        Native.Rect? reservedHost = null)
    {
        var previous = DisplayedBounds(host);
        if (!compact && reservedHost is null && EqualBounds(previous, target))
            return true;

        var frame = reservedHost ?? (compact ? target : HostBoundsFor(host, target));
        double scale = WindowScale(window);
        SetViewportBounds(target, frame, scale);
        if (!PlaceWindow(window, host, frame))
        {
            SetViewportBounds(previous, host, scale);
            return false;
        }
        if (EqualBounds(host, frame) && !EqualBounds(previous, target) && registeredHandle != IntPtr.Zero)
            QueueDockRefresh();
        return true;
    }

    private bool ResizeLayerHost(Native.Rect target, double scale)
    {
        if (target.Width > short.MaxValue || target.Height > short.MaxValue ||
            (long)target.Width * target.Height * 4 > int.MaxValue ||
            !Native.GetWindowRect(registeredHandle, out var current) ||
            WindowScale(registeredHandle) != scale)
            return false;
        if (EqualBounds(current, target))
            return true;
        var content = DisplayedBounds(current);
        if (content.Width <= 0 || content.Height <= 0 || !target.Contains(content))
            return false;

        // A native resize can expose a blank layered surface before WPF presents. Submit
        // the pixels and the size together, then let WPF resume drawing at the new size.
        RenderTargetBitmap frame;
        try
        {
            frame = CaptureLayerContent(content, scale);
        }
        catch (OutOfMemoryException)
        {
            return false;
        }

        // WPF synchronizes its render thread on WM_WINDOWPOSCHANGING. Pair it with
        // WM_WINDOWPOSCHANGED after the viewport is rebased so no old frame can
        // overwrite the new layer with the previous viewport offset.
        IntPtr window = registeredHandle;
        Native.NotifyLayerPosition(window, Native.WindowPosChanging, target, PlacementFlags(current, target));
        try
        {
            return Native.ResizeLayer(window, content, target, frame) &&
                Native.GetWindowRect(window, out var updated) && EqualBounds(updated, target) &&
                WindowScale(window) == scale;
        }
        finally
        {
            if (Native.GetWindowRect(window, out var applied))
            {
                SetViewportBounds(content, applied, WindowScale(window));
                Native.NotifyLayerPosition(window, Native.WindowPosChanged, applied, PlacementFlags(current, applied));
            }
        }
    }

    private RenderTargetBitmap CaptureLayerContent(Native.Rect content, double scale)
    {
        viewport.UpdateLayout();

        // Capture the card at its viewport coordinates so the transparent reserve
        // does not shift the snapshot or clip its bottom and right edges.
        var snapshot = new DrawingVisual();
        var origin = view.TranslatePoint(new Point(), viewport);
        var size = new Size(content.Width / scale, content.Height / scale);
        using (var drawing = snapshot.RenderOpen())
        {
            var brush = new VisualBrush(viewport)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(origin, size)
            };
            drawing.DrawRectangle(brush, null, new Rect(size));
        }
        var frame = new RenderTargetBitmap(content.Width, content.Height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        frame.Render(snapshot);
        return frame;
    }
}

internal static partial class Native
{
    public static void NotifyLayerPosition(IntPtr window, int message, Rect bounds, uint flags)
    {
        var position = new WindowPos
        {
            Window = window, X = bounds.Left, Y = bounds.Top, Width = bounds.Width, Height = bounds.Height, Flags = flags
        };
        SendMessage(window, message, IntPtr.Zero, ref position);
    }

    public static bool ResizeLayer(IntPtr window, Rect content, Rect target, BitmapSource frame)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return false;
        var info = new BitmapInfo
        {
            Size = (uint)Marshal.SizeOf<BitmapInfo>(), Width = target.Width, Height = -target.Height,
            Planes = 1, BitCount = 32
        };
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            bitmap = CreateDIBSection(dc, in info, 0, out IntPtr pixels, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero)
                return false;
            int stride = target.Width * 4;
            int x = content.Left - target.Left;
            int y = content.Top - target.Top;
            int bytes = (content.Height - 1) * stride + content.Width * 4;
            frame.CopyPixels(Int32Rect.Empty, pixels + y * stride + x * 4, bytes, stride);
            var old = SelectObject(dc, bitmap);
            if (old == IntPtr.Zero || old == new IntPtr(-1))
                return false;
            try
            {
                const uint useAlpha = 2;
                var position = new Point(target.Left, target.Top);
                var size = new Point(target.Width, target.Height);
                var origin = new Point(0, 0);
                const byte sourceAlpha = 1;
                var blend = new Blend { Opacity = 255, AlphaFormat = sourceAlpha };
                return UpdateLayeredWindow(window, IntPtr.Zero, in position, in size, dc, in origin, 0, in blend, useAlpha);
            }
            finally
            {
                SelectObject(dc, old);
            }
        }
        finally
        {
            if (bitmap != IntPtr.Zero)
                DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blend { public byte Operation, Flags, Opacity, AlphaFormat; }

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, in Point position, in Point size,
        IntPtr dc, in Point origin, uint colorKey, in Blend blend, uint flags);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, ref WindowPos lParam);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, in BitmapInfo info, uint usage, out IntPtr pixels,
        IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr value);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);
}
