using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Forms = System.Windows.Forms;

namespace HanLin.ToDo;

// 自绘二次确认框，默认焦点落在取消按钮。
internal sealed class ConfirmDialog : Window
{
    private readonly CheckBox? deleteCopy;

    private ConfirmDialog(string title, string message, string confirmLabel, string? checkLabel,
        string? filename = null, Func<string, string?>? rename = null, bool noticeOnly = false, bool fromSettings = false)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Ui.ConfigureText(this);
        Title = title;
        if (noticeOnly || fromSettings)
            Ui.SetTheme(new NoteTheme { ColorMode = Ui.ColorMode }, Resources);

        var heading = Ui.Heading(title, 15);
        var body = Ui.Text(message, 13, "MutedBrush");
        body.TextWrapping = TextWrapping.Wrap;
        var messageScroll = new ScrollViewer
        {
            Content = body,
            MaxWidth = 340,
            MaxHeight = 260,
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        messageScroll.SetResourceReference(StyleProperty, "NoteScroll");
        System.Windows.Automation.AutomationProperties.SetName(messageScroll, "说明");
        var input = filename is null ? null : Ui.Input("新文件名", filename);
        if (input is not null)
        {
            input.Width = 340;
            input.MaxLength = 255;
            input.Margin = new Thickness(0, 10, 0, 0);
        }
        var error = Ui.Text("", 12, "OverdueBrush");
        error.TextWrapping = TextWrapping.Wrap;
        error.MaxWidth = 340;
        error.Visibility = Visibility.Collapsed;

        FrameworkElement? checkRow = null;
        CheckBox? check = null;
        if (checkLabel is { Length: > 0 })
        {
            check = new CheckBox
            {
                Style = (Style)Application.Current.FindResource("SoftCheck"),
                Width = 20,
                Height = 20,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            System.Windows.Automation.AutomationProperties.SetName(check, checkLabel);
            var text = Ui.Text(checkLabel, 12, "MutedBrush");
            text.TextWrapping = TextWrapping.Wrap;
            text.MaxWidth = 300;
            text.Cursor = Cursors.Hand;
            text.VerticalAlignment = VerticalAlignment.Center;
            text.MouseLeftButtonUp += (_, args) =>
            {
                args.Handled = true;
                check!.IsChecked = check!.IsChecked != true;
            };
            var row = new Grid
            {
                Margin = new Thickness(0, 12, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(check);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            checkRow = row;
        }
        deleteCopy = check;

        var cancel = Ui.Button("取消", () => DialogResult = false);
        cancel.MinWidth = 76;
        cancel.IsDefault = rename is null;
        cancel.SetResourceReference(Control.BorderBrushProperty, "EdgeBrush");
        var confirm = Ui.Button(confirmLabel, () =>
        {
            string? reason = input is null ? null : rename?.Invoke(input.Text.Trim());
            if (reason is null)
                DialogResult = true;
            else
            {
                error.Text = reason;
                error.Visibility = Visibility.Visible;
                input?.Focus();
            }
        });
        confirm.MinWidth = 76;
        confirm.Margin = new Thickness(noticeOnly ? 0 : 8, 0, 0, 0);
        confirm.IsDefault = noticeOnly || rename is not null;
        if (noticeOnly)
        {
            confirm.Tag = "Primary";
            confirm.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
            confirm.SetResourceReference(Control.ForegroundProperty, "AccentInkBrush");
        }
        else if (rename is null)
        {
            confirm.Tag = "Danger";
            confirm.SetResourceReference(Control.BackgroundProperty, "TintBrush");
            confirm.SetResourceReference(Control.ForegroundProperty, "OverdueBrush");
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        if (!noticeOnly)
            buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);

        var stack = new StackPanel();
        stack.Children.Add(heading);
        stack.Children.Add(messageScroll);
        if (input is not null)
        {
            stack.Children.Add(input);
            stack.Children.Add(error);
        }
        if (checkRow is not null)
            stack.Children.Add(checkRow);
        stack.Children.Add(buttons);

        if (fromSettings)
        {
            stack.Margin = new Thickness(20, 4, 20, 14);
            stack.Children.Remove(heading);
            var frame = new DockPanel { Width = 388 };
            var header = SettingsChrome.Header(this, title, () => DialogResult = false);
            DockPanel.SetDock(header, Dock.Top);
            frame.Children.Add(header);
            frame.Children.Add(stack);
            Content = SettingsChrome.Frame(frame);
        }
        else
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(22, 20, 22, 20),
                Child = stack,
                Effect = new DropShadowEffect
                {
                    BlurRadius = 26,
                    ShadowDepth = 6,
                    Direction = 270,
                    Opacity = 0.22,
                    Color = Colors.Black
                }
            };
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
            var outer = new Grid { Margin = new Thickness(24) };
            outer.Children.Add(card);
            Content = outer;
        }

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(Owner ?? this).Handle;
            var work = Forms.Screen.FromHandle(hwnd).WorkingArea;
            var dpi = Native.GetDpiForWindow(hwnd);
            if (dpi != 0)
            {
                messageScroll.MaxWidth = Math.Clamp(work.Width * 96.0 / dpi - 100, 160, 340);
                messageScroll.MaxHeight = Math.Clamp(work.Height * 96.0 / dpi - 210, 48, 260);
                if (fromSettings && Content is Border { Child: Border { Child: DockPanel frame } })
                    frame.Width = Math.Min(frame.Width, Math.Max(1, work.Width * 96.0 / dpi - 28));
            }
        };
        ContentRendered += (_, _) => KeepInWorkArea();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                DialogResult = false;
            }
        };
        Loaded += (_, _) =>
        {
            Ui.Fade(this, 0, 1, 120);
            if (input is null)
                (noticeOnly ? confirm : cancel).Focus();
            else
            {
                input.Focus();
                input.Select(0, System.IO.Path.GetFileNameWithoutExtension(filename!).Length);
            }
        };
    }

    private void KeepInWorkArea()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!Native.GetWindowRect(hwnd, out var bounds))
            return;
        var screen = Forms.Screen.FromHandle(new WindowInteropHelper(Owner ?? this).Handle);
        var work = screen.WorkingArea;
        int left = Math.Clamp(bounds.Left, work.Left, Math.Max(work.Left, work.Right - bounds.Width));
        int top = Math.Clamp(bounds.Top, work.Top, Math.Max(work.Top, work.Bottom - bounds.Height));
        if (left != bounds.Left || top != bounds.Top)
            Native.SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0,
                Native.NoSize | Native.NoZOrder | Native.NoActivate);
    }

    // 返回确认结果和勾选状态；owner 不可见时退回屏幕居中。
    public static ConfirmChoice Ask(Window? owner, string title, string message, string confirmLabel = "移除",
        string? checkLabel = null, bool topmost = false)
    {
        var dialog = new ConfirmDialog(title, message, confirmLabel, checkLabel, fromSettings: owner is SettingsWindow)
        {
            Topmost = topmost
        };
        Center(dialog, owner);
        bool confirmed = dialog.ShowDialog() == true;
        return new ConfirmChoice(confirmed, confirmed && dialog.deleteCopy?.IsChecked == true);
    }

    public static bool Rename(Window? owner, string filename, Func<string, string?> apply)
    {
        var dialog = new ConfirmDialog("重命名附件", "新名称会同步到引用此副本的所有待办。", "保存", null, filename, apply);
        Center(dialog, owner);
        return dialog.ShowDialog() == true;
    }

    public static void StartupError(string message)
    {
        var dialog = new ConfirmDialog("寒淋待办启动失败", message, "确定", null, noticeOnly: true);
        Center(dialog, null);
        dialog.ShowDialog();
    }

    private static void Center(Window dialog, Window? owner)
    {
        if (owner is { IsVisible: true })
            dialog.Owner = owner;
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }
}

internal sealed record ConfirmChoice(bool Confirmed, bool DeleteFiles);
