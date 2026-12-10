using System;
using System.Windows;
using System.Windows.Media;

namespace HanLin.ToDo;

internal sealed class DesktopEdgeHighlight : FrameworkElement
{
    private const double LineWidth = 2;
    private const double EdgeInset = 2;

    private static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        "LineBrush", typeof(Brush), typeof(DesktopEdgeHighlight),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private ResizeEdge edges;
    private CornerRadius corners;

    public DesktopEdgeHighlight()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        SetResourceReference(LineBrushProperty, "AccentBrush");
    }

    public void Show(ResizeEdge next, bool preview = false)
    {
        double opacity = preview ? 0.55 : 1;
        if (Opacity != opacity)
            Opacity = opacity;
        if (edges == next)
            return;
        edges = next;
        InvalidateVisual();
    }

    public void SetCorners(CornerRadius value)
    {
        if (corners == value)
            return;
        corners = value;
        if (edges != ResizeEdge.None)
            InvalidateVisual();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (edges == ResizeEdge.None || GetValue(LineBrushProperty) is not Brush brush)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double width = AlignToPixel(ActualWidth, dpi.DpiScaleX);
        double height = AlignToPixel(ActualHeight, dpi.DpiScaleY);
        double insetX = AlignToPixel(EdgeInset, dpi.DpiScaleX);
        double insetY = AlignToPixel(EdgeInset, dpi.DpiScaleY);
        double strokeX = AlignToPixel(LineWidth, dpi.DpiScaleX);
        double strokeY = AlignToPixel(LineWidth, dpi.DpiScaleY);
        DrawEdge(ResizeEdge.Top, insetY, Math.Max(corners.TopLeft, corners.TopRight));
        DrawEdge(ResizeEdge.Bottom, height - insetY - strokeY, Math.Max(corners.BottomLeft, corners.BottomRight));
        DrawEdge(ResizeEdge.Left, insetX, Math.Max(corners.TopLeft, corners.BottomLeft));
        DrawEdge(ResizeEdge.Right, width - insetX - strokeX, Math.Max(corners.TopRight, corners.BottomRight));

        void DrawEdge(ResizeEdge edge, double offset, double radius)
        {
            if ((edges & edge) == 0)
                return;

            bool horizontal = edge is ResizeEdge.Top or ResizeEdge.Bottom;
            double scale = horizontal ? dpi.DpiScaleX : dpi.DpiScaleY;
            double limit = horizontal ? width : height;
            // Only the two corners on this edge affect its equal end margins.
            double end = (Math.Ceiling(Math.Max(8, radius) * scale) + DevicePixels(EdgeInset, scale)) / scale;
            double length = limit - 2 * end;
            if (length <= 0)
                return;
            var line = horizontal
                ? new Rect(end, offset, length, strokeY)
                : new Rect(offset, end, strokeX, length);
            var guidelines = new GuidelineSet([line.Left, line.Right], [line.Top, line.Bottom]);
            guidelines.Freeze();
            dc.PushGuidelineSet(guidelines);
            dc.DrawRectangle(brush, null, line);
            dc.Pop();
        }
    }

    private static int DevicePixels(double value, double scale) =>
        (int)Math.Round(value * scale, MidpointRounding.AwayFromZero);

    private static double AlignToPixel(double value, double scale) =>
        DevicePixels(value, scale) / scale;
}
