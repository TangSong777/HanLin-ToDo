using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Point = System.Windows.Point;
using Rectangle = System.Drawing.Rectangle;

namespace HanLin.ToDo;

internal sealed class DesktopDockShadow : Grid
{
    private readonly Silhouette shape = new();

    public DesktopDockShadow()
    {
        Visibility = Visibility.Collapsed;
        IsHitTestVisible = false;
        Margin = new Thickness(-DesktopNoteView.ShadowMargin);
        shape.Effect = new DropShadowEffect { Color = Colors.Black, Opacity = 0.13, BlurRadius = 15, ShadowDepth = 2 };
        Children.Add(shape);
    }

    public void SetShape(Geometry? group, Geometry? clip, Matrix? transform)
    {
        Visibility = group is null ? Visibility.Collapsed : Visibility.Visible;
        Clip = clip;
        shape.SetGeometry(group, transform);
    }

    public static CornerRadius Corners(DesktopDock.Pane pane, IReadOnlyList<DesktopDock.Join> joins)
    {
        var r = pane.Card;
        return new CornerRadius(At(r.Left, r.Top), At(r.Right, r.Top), At(r.Right, r.Bottom), At(r.Left, r.Bottom));

        double At(int x, int y)
        {
            foreach (var join in joins)
            {
                if (join.First != pane.Handle && join.Last != pane.Handle)
                    continue;
                int across = join.AlongX ? x : y;
                int along = join.AlongX ? y : x;
                if (join.At == across && join.From <= along && along <= join.To)
                    return 0;
            }
            return pane.Radius;
        }
    }

    public static Geometry CardGeometry(Rectangle r, CornerRadius corners, double scale)
    {
        double tl = corners.TopLeft * scale, tr = corners.TopRight * scale;
        double bl = corners.BottomLeft * scale, br = corners.BottomRight * scale;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(r.Left + tl, r.Top), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(r.Right - tr, r.Top), true, false);
            Corner(new Point(r.Right, r.Top + tr), tr);
            ctx.LineTo(new Point(r.Right, r.Bottom - br), true, false);
            Corner(new Point(r.Right - br, r.Bottom), br);
            ctx.LineTo(new Point(r.Left + bl, r.Bottom), true, false);
            Corner(new Point(r.Left, r.Bottom - bl), bl);
            ctx.LineTo(new Point(r.Left, r.Top + tl), true, false);
            Corner(new Point(r.Left + tl, r.Top), tl);

            void Corner(Point end, double radius)
            {
                if (radius > 0)
                    ctx.ArcTo(end, new System.Windows.Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
                else
                    ctx.LineTo(end, true, false);
            }
        }
        geometry.Freeze();
        return geometry;
    }

    private sealed class Silhouette : FrameworkElement
    {
        private Geometry? geometry;
        private MatrixTransform? transform;

        public void SetGeometry(Geometry? value, Matrix? matrix)
        {
            if (geometry == value && transform?.Matrix == matrix)
                return;
            geometry = value;
            transform = matrix is { } m ? new MatrixTransform(m) : null;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (geometry is null || transform is null)
                return;
            // Limit the effect input to this HWND and the blur's sampling margin.
            dc.PushClip(new RectangleGeometry(new Rect(-22, -22, ActualWidth + 44, ActualHeight + 44)));
            dc.PushTransform(transform);
            dc.DrawGeometry(Brushes.Black, null, geometry);
            dc.Pop();
            dc.Pop();
        }
    }
}
