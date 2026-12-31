using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HanLin.Base;

namespace HanLin.ToDo;

internal static class SettingsChrome
{
    internal static Border Frame(FrameworkElement content)
    {
        var surface = new Border { CornerRadius = new(Metrics.RadiusInner), Child = content };
        surface.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        surface.SizeChanged += (_, args) => content.Clip =
            new RectangleGeometry(new Rect(args.NewSize), Metrics.RadiusInner, Metrics.RadiusInner);
        RenderOptions.SetClearTypeHint(surface, ClearTypeHint.Enabled);
        var frame = new Border { CornerRadius = new(Metrics.RadiusWindow), Padding = new(Metrics.SizeFrame), Child = surface };
        frame.SetResourceReference(Border.BackgroundProperty, "WindowOutlineBrush");
        return frame;
    }

    internal static Border Header(Window window, string title, Action dismiss)
    {
        var caption = new DockPanel { Height = Metrics.SizeCaption - Metrics.SizeStroke, Margin = new(18, 0, 10, 0) };
        var close = Ui.CaptionClose("关闭", dismiss);
        close.ToolTip = "关闭（Esc）";
        DockPanel.SetDock(close, Dock.Right);
        caption.Children.Add(close);
        caption.Children.Add(new Image { Source = Ui.AppIcon(32), Width = Metrics.SizeMark, Height = Metrics.SizeMark, Margin = new(0, 0, 8, 0) });
        var name = Ui.Heading(title, 18);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        caption.Children.Add(name);
        var header = new Border { Child = caption, BorderThickness = new(0, 0, 0, 1) };
        header.SetResourceReference(Border.BackgroundProperty, "HeaderBrush");
        header.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        header.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ButtonState != System.Windows.Input.MouseButtonState.Pressed) return;
            args.Handled = true;
            window.DragMove();
        };
        return header;
    }

    internal static StackPanel Group(Panel page, string title)
    {
        var fields = new StackPanel();
        var heading = Ui.Text(title, 15, "InkBrush");
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new(0, 0, 0, 8);
        fields.Children.Add(heading);
        var card = new Border
        {
            Child = fields, CornerRadius = new(Metrics.RadiusCard), BorderThickness = new(1),
            Margin = new(0, page.Children.Count == 0 ? 0 : 10, 0, 0), Padding = new(Metrics.SpaceCard, Metrics.SpaceRow, Metrics.SpaceCard, Metrics.SpaceMd)
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
        page.Children.Add(card);
        return fields;
    }

    internal static Border Footer(FrameworkElement content)
    {
        var footer = new Border { Child = content, Padding = new(20, 10, 20, 12), BorderThickness = new(0, 1, 0, 0) };
        footer.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        footer.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return footer;
    }
}
