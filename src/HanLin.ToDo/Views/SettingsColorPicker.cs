using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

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
        Ui.SetTheme(new NoteTheme { ColorMode = Ui.ColorMode }, Resources);
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13;

        var frame = new DockPanel();
        var header = SettingsChrome.Header(this, caption, () => DialogResult = false);
        DockPanel.SetDock(header, Dock.Top);
        frame.Children.Add(header);
        var body = new StackPanel { Margin = new Thickness(20, 12, 20, 12) };
        swatch = new Border { Height = 48, Margin = new Thickness(0, 0, 0, 12),
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        swatch.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
        body.Children.Add(swatch);

        body.Children.Add(Ui.Text("色值", 13, "MutedBrush"));
        hex = Ui.Input("十六进制颜色");
        hex.MaxLength = 7;
        hex.Margin = new Thickness(0, 4, 0, 0);
        hex.ToolTip = "格式为 #RRGGBB，例如 #E48887。";
        body.Children.Add(hex);
        var invalid = Ui.Text("请输入 # 加六位十六进制颜色值。", 12, "OverdueBrush");
        invalid.Margin = new Thickness(0, 4, 0, 0);
        invalid.TextWrapping = TextWrapping.Wrap;
        invalid.Visibility = Visibility.Collapsed;
        body.Children.Add(invalid);
        string[] names = ["红", "绿", "蓝"];
        for (int i = 0; i < channels.Length; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var name = Ui.Text(names[i], 13, "InkBrush");
            name.Width = 34;
            name.VerticalAlignment = VerticalAlignment.Center;
            var value = Ui.Text("", 13, "MutedBrush");
            value.Width = 31;
            value.TextAlignment = TextAlignment.Right;
            value.VerticalAlignment = VerticalAlignment.Center;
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
                {
                    ShowColor(Color.FromRgb((byte)channels[0].Value, (byte)channels[1].Value, (byte)channels[2].Value), true);
                    invalid.Visibility = Visibility.Collapsed;
                }
            };
            channels[i] = slider;
            value.Text = "0";
            row.Children.Add(slider);
            body.Children.Add(row);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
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
        var footer = SettingsChrome.Footer(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        frame.Children.Add(footer);
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.SetResourceReference(StyleProperty, "NoteScroll");
        frame.Children.Add(scroll);
        Content = SettingsChrome.Frame(frame);
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(owner).Handle;
            var work = Forms.Screen.FromHandle(hwnd).WorkingArea;
            var scale = Math.Max(96u, Native.GetDpiForWindow(hwnd)) / 96.0;
            Width = Math.Min(Width, Math.Max(1, work.Width / scale - 24));
            MaxHeight = Math.Max(1, work.Height / scale - 24);
        };

        hex.TextChanged += (_, _) =>
        {
            if (updating)
                return;
            var valid = NoteTheme.IsColor(hex.Text);
            apply.IsEnabled = valid;
            invalid.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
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
