using System;
using System.Windows;
using System.Windows.Media;

namespace HanLin.ToDo;

internal sealed class DesktopDockDividers : FrameworkElement
{
    private const double WidthInDips = 1.5;
    private static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        "Fill", typeof(Brush), typeof(DesktopDockDividers),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private Geometry? geometry;
    private MatrixTransform? transform;

    public DesktopDockDividers()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        SetResourceReference(FillProperty, "DockDividerBrush");
    }

    public void SetShape(Geometry? shape, Matrix? screenToCard)
    {
        if (geometry == shape && transform?.Matrix == screenToCard)
            return;
        geometry = shape;
        transform = screenToCard is { } matrix ? new MatrixTransform(matrix) : null;
        transform?.Freeze();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (geometry is null || transform is null || GetValue(FillProperty) is not Brush brush)
            return;
        dc.PushTransform(transform);
        dc.DrawGeometry(brush, null, geometry);
        dc.Pop();
    }

    public static Geometry CreateGeometry(DesktopDock.Group group)
    {
        // The shared boundary lies between device pixels. Use equal whole-pixel halves.
        double half = Math.Max(1, Math.Round(WidthInDips * group.Panes[0].Scale / 2, MidpointRounding.AwayFromZero));
        var dividers = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var join in group.Joins)
        {
            double length = join.To - join.From;
            var segment = join.AlongX
                ? new Rect(join.At - half, join.From, 2 * half, length)
                : new Rect(join.From, join.At - half, length, 2 * half);
            dividers.Children.Add(new RectangleGeometry(segment));
        }
        dividers.Freeze();
        return dividers;
    }
}
