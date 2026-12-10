using System.Windows;
using System.Windows.Controls;

namespace HanLin.ToDo;

internal sealed class DesktopSnapGuide : Grid
{
    private readonly DesktopEdgeHighlight lines = new();
    private readonly TextBlock label = Ui.Text("", 11, "AccentInkBrush");
    private readonly Border badge;

    public DesktopSnapGuide()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        Children.Add(lines);

        label.TextWrapping = TextWrapping.Wrap;
        label.TextAlignment = TextAlignment.Center;
        badge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8, 0, 8, 9),
            Padding = new Thickness(8, 3, 8, 3),
            CornerRadius = new CornerRadius(5),
            Visibility = Visibility.Collapsed,
            Child = label
        };
        badge.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        Children.Add(badge);
    }

    public void Show(ResizeEdge edges, string? caption)
    {
        lines.Show(edges);
        if (label.Text != (caption ?? ""))
            label.Text = caption ?? "";
        badge.Visibility = caption is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetCorners(CornerRadius corners) => lines.SetCorners(corners);
}
