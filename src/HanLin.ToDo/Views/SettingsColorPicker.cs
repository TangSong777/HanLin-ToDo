using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HanLin.ToDo;

internal sealed class SettingsColorPicker : Window
{
    private readonly TextBox hex;
    private readonly Border swatch;
    private readonly Button apply;
    private readonly Slider[] channels = new Slider[3];
    private bool updating;

    public SettingsColorPicker(Window owner, string caption, Color initial)
    {
        Owner = owner;
        Title = caption;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 360;
        Background = Brushes.Transparent;
        Ui.ConfigureText(this);
        Ui.SetTheme(new NoteTheme(), Resources);

        var body = new StackPanel();
        body.Children.Add(Ui.Heading(caption, 18));
        swatch = new Border { Height = 40, Margin = new Thickness(0, 14, 0, 10),
            CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
        swatch.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
        body.Children.Add(swatch);

        hex = Ui.Input("十六进制颜色");
        hex.MaxLength = 7;
        body.Children.Add(hex);
        string[] names = ["红", "绿", "蓝"];
        for (int i = 0; i < channels.Length; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var name = Ui.Text(names[i], 13, "InkBrush");
            name.Width = 34;
            var value = Ui.Text("", 13, "MutedBrush");
            value.Width = 31;
            value.TextAlignment = TextAlignment.Right;
            DockPanel.SetDock(value, Dock.Right);
            row.Children.Add(name);
            row.Children.Add(value);
            var slider = new Slider { Maximum = 255, SmallChange = 1, LargeChange = 16, TickFrequency = 1,
                IsSnapToTickEnabled = true };
            slider.AutomationName(names[i]);
            slider.SetResourceReference(StyleProperty, "SettingsSlider");
            slider.ValueChanged += (_, _) =>
            {
                value.Text = ((int)slider.Value).ToString(CultureInfo.InvariantCulture);
                if (!updating)
                    ShowColor(Color.FromRgb((byte)channels[0].Value, (byte)channels[1].Value, (byte)channels[2].Value), true);
            };
            channels[i] = slider;
            value.Text = "0";
            row.Children.Add(slider);
            body.Children.Add(row);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0) };
        var cancel = Ui.Button("取消", () => DialogResult = false);
        cancel.SetResourceReference(Control.BorderBrushProperty, "EdgeBrush");
        cancel.Width = 84;
        cancel.Height = 36;
        actions.Children.Add(cancel);
        apply = Ui.Button("确定", () => DialogResult = true, primary: true);
        apply.IsDefault = true;
        apply.Width = 84;
        apply.Height = 36;
        apply.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(apply);
        body.Children.Add(actions);

        var frame = new Border { Child = body, Padding = new Thickness(20), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10) };
        frame.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
        Content = frame;

        hex.TextChanged += (_, _) =>
        {
            if (updating)
                return;
            var valid = NoteTheme.IsColor(hex.Text);
            apply.IsEnabled = valid;
            if (valid)
                ShowColor(Ui.ColorFrom(hex.Text), false);
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape)
                return;
            args.Handled = true;
            DialogResult = false;
        };
        Loaded += (_, _) =>
        {
            hex.Focus();
            hex.SelectAll();
        };
        ShowColor(initial, true);
    }

    public string Selection { get; private set; } = "";

    private void ShowColor(Color color, bool writeHex)
    {
        Selection = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        swatch.Background = Ui.Brush(color);
        updating = true;
        channels[0].Value = color.R;
        channels[1].Value = color.G;
        channels[2].Value = color.B;
        if (writeHex)
            hex.Text = Selection;
        updating = false;
        apply.IsEnabled = true;
    }
}
