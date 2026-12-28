using System;
using System.Windows;
using System.Linq;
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
        string? filename = null, Func<string, string?>? rename = null, bool noticeOnly = false, bool fromSettings = false, string[]? categories = null,
        bool linkLabel = false)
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
        var inputLabel = linkLabel ? "显示文字" : categories is null ? "新文件名" : "归档分类";
        var input = filename is null ? null : Ui.Input(inputLabel, filename);
        if (input is not null)
        {
            input.Width = 340;
            input.MaxLength = linkLabel ? 0 : categories is null ? 255 : 32;
            if (linkLabel)
            {
                input.TextWrapping = TextWrapping.Wrap;
                input.MaxLines = 5;
                input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                TextNoteView.SetupEditMenu(input);
            }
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
        if (noticeOnly || linkLabel)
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
            if (categories is not null)
            {
                var choices = new WrapPanel { Width = 340 };
                foreach (var name in categories)
                {
                    var choice = Ui.Button(name, () =>
                    {
                        input.Text = name;
                        input.Focus();
                        input.SelectAll();
                    });
                    choice.FontSize = 12;
                    choice.Margin = new Thickness(0, 5, 4, 0);
                    choice.SetResourceReference(Control.BackgroundProperty, "TintBrush");
                    choices.Children.Add(choice);
                }
                stack.Children.Add(new ScrollViewer
                {
                    Content = choices, MaxHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Style = (Style)Application.Current.FindResource("NoteScroll")
                });
                if (filename!.Length > 0)
                    buttons.Children.Insert(0, Ui.Button("取消归档", () =>
                    {
                        input.Text = "";
                        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }));
            }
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
                Child = stack
            };
            var shadow = new Border
            {
                CornerRadius = card.CornerRadius,
                IsHitTestVisible = false,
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
            shadow.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            RenderOptions.SetClearTypeHint(card, ClearTypeHint.Enabled);
            var outer = new Grid { Margin = new Thickness(24) };
            outer.Children.Add(shadow);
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
                if (linkLabel) input.SelectAll();
                else input.Select(0, System.IO.Path.GetFileNameWithoutExtension(filename!).Length);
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

    public static void Archive(TextNoteInfo note, string[] categories, Func<string?, string?> save)
    {
        var dialog = new ConfirmDialog("归档便签", "输入新分类或选择已有分类。归档后便签会从桌面收起。",
            "归档", null, note.Archive ?? "", name =>
            {
                if (name.Length == 0)
                    return note.Archive is null ? "请填写分类名称。" : save(null);
                if (name == "未归档")
                    return "请使用其他分类名称。";
                return save(categories.FirstOrDefault(c => c.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name);
            }, fromSettings: true, categories: categories) { Topmost = true };
        Center(dialog, null);
        dialog.ShowDialog();
    }

    internal static string? EditLinkLabel(string label)
    {
        string? result = null;
        var dialog = new ConfirmDialog("编辑显示文字", "仅修改这处链接的显示文字。", "保存", null, label, value =>
        {
            if (value.Length == 0) return "请输入显示文字。";
            result = value.ReplaceLineEndings(" ");
            return null;
        }, linkLabel: true) { Topmost = true };
        Center(dialog, null);
        return dialog.ShowDialog() == true && result != label ? result : null;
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
