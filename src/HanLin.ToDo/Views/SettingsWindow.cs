using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using HanLin.Base;

namespace HanLin.ToDo;

internal sealed class SettingsWindow : TrayWindow
{
    private readonly TextBox accent;
    private readonly TextBox surface;
    private readonly FontPicker colorMode;
    private readonly FontPicker font;
    private readonly FontPicker titleFont;
    private readonly Slider size;
    private readonly Slider radius;
    private readonly Slider padding;
    private readonly Slider zoom;
    private readonly TextBox width;
    private readonly TextBox height;
    private readonly TextBox workingDirectory;
    private readonly CheckBox startup;
    private readonly CheckBox showCompleted;
    private readonly CheckBox animations;
    private readonly CheckBox defaultPinned;
    private readonly TextBlock sizeLockHint = Ui.Text("解锁便签后可调整尺寸和界面比例。", 12, "MutedBrush");
    private readonly TextBlock message = Ui.Text("", 12, "OverdueBrush");
    private readonly Func<Task<(int Removed, long Bytes, string? Error)>> cleanAttachments;
    private int displayedWidth;
    private int displayedHeight;
    private int displayedScale;
    internal NoteSpacing? PreviewSpacing { get; private set; }
    internal event Action<NoteSpacing?>? SpacingChanged;

    public SettingsWindow(NotePreferences preferences, bool startWithWindows, string currentDirectory, string? defaultDirectory,
        Action openTasks, Action openFolder, Func<NotePreferences, bool, string, string?> save,
        Func<Task<(int Removed, long Bytes, string? Error)>> cleanAttachments, Forms.Screen screen)
    {
        this.cleanAttachments = cleanAttachments;
        var theme = preferences.Theme;
        Ui.ConfigureText(this);
        Title = "寒淋待办 · 设置";
        Icon = Ui.AppIcon();
        Width = Metrics.SizeSettingsW;
        Height = Metrics.SizeSettingsH;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13;
        SetResourceReference(TextElement.ForegroundProperty, "InkBrush");
        var frame = new DockPanel();
        frame.SetResourceReference(Panel.BackgroundProperty, "SettingsCanvasBrush");
        Content = SettingsChrome.Frame(frame);
        // 点击空白处时释放键盘焦点，避免焦点描线停留在按钮上。
        PreviewMouseDown += (_, e) => FocusCues.ReleaseFocusOnBlank(this, e.OriginalSource);

        var header = SettingsChrome.Header(this, "设置", Close);
        DockPanel.SetDock(header, Dock.Top);
        frame.Children.Add(header);
        var tabs = new TabControl { Margin = new Thickness(Metrics.SpaceGutter, Metrics.SpaceMd, Metrics.SpaceGutter, 0) };
        tabs.SetResourceReference(StyleProperty, "SettingsTabs");
        tabs.AutomationName("设置分类");
        var general = SectionContent();
        var appearance = SectionContent();
        var data = SectionContent();
        var about = SectionContent();
        AddSection(tabs, "常规", general);
        AddSection(tabs, "外观", appearance);
        AddSection(tabs, "数据", data);
        AddSection(tabs, "关于", about);
        tabs.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged) return;
            double tabWidth = Math.Clamp(args.NewSize.Width / tabs.Items.Count - Metrics.SpaceXs, 1, Metrics.SizeTabW);
            foreach (TabItem tab in tabs.Items)
                tab.Width = tabWidth;
        };
        displayedWidth = theme.Width;
        displayedHeight = theme.Height;
        displayedScale = theme.Scale;
        var typography = SettingsChrome.Group(appearance, "字体和间距");
        var geometry = SettingsChrome.Group(appearance, "尺寸和比例");
        var dimensions = FieldRow();
        width = AddDimension(dimensions, "宽度（DIP）", theme.Width);
        height = AddDimension(dimensions, "高度（DIP）", theme.Height);
        geometry.Children.Add(dimensions);
        zoom = Scale(geometry, "界面比例", theme.Scale, NoteTheme.MinimumScale, NoteTheme.MaximumScale, "%", 5);
        sizeLockHint.Margin = new Thickness(0, 5, 0, 0);
        sizeLockHint.TextWrapping = TextWrapping.Wrap;
        geometry.Children.Add(sizeLockHint);
        FollowWindowGeometry(preferences);

        var colors = SettingsChrome.Group(appearance, "配色");
        var modes = FieldRow();
        colorMode = AddPicker(modes, "界面主题", (int)theme.ColorMode, null, "与系统保持一致", "明亮", "暗黑");
        colors.Children.Add(modes);
        var colorRow = FieldRow();
        accent = ColorField(colorRow, "主色", theme.Accent);
        surface = ColorField(colorRow, "底色", theme.Surface);
        colors.Children.Add(colorRow);
        var typefaces = FieldRow();
        string yueHei = Ui.HasYueHei ? "悦黑常规体" : "悦黑常规体（本机未安装）";
        string hanSans = Ui.HasSourceHanSans ? "思源黑体" : "思源黑体（本机未安装）";
        FontFamily[] families = [Ui.Resolve(NoteFonts.YaHei), Ui.Resolve(NoteFonts.SimSun),
            Ui.Resolve(NoteFonts.YueHei), Ui.Resolve(NoteFonts.SourceHanSans)];
        string[] options = ["微软雅黑", "宋体", yueHei, hanSans];
        font = AddPicker(typefaces, "清单字体", FontIndex(theme.Font), families, options);
        titleFont = AddPicker(typefaces, "标题栏字体", TitleIndex(theme.TitleFont), families, options);
        typography.Children.Add(typefaces);
        size = Scale(typography, "正文字号", theme.Size,
            Metrics.SettingsSizeMin, Metrics.SettingsSizeMax, " 磅", format: NoteTypography.Points);
        var gap = Scale(typography, "段内行距", theme.LineGap,
            Metrics.SettingsLineGapMin, Metrics.SettingsLineGapMax, " px");
        var paragraphGap = Scale(typography, "段落间距", theme.ParagraphGap,
            Metrics.SettingsParagraphGapMin, Metrics.SettingsParagraphGapMax, " px");
        gap.ToolTip = "自动折行或按 Shift+Enter 换行时的额外行距";
        paragraphGap.ToolTip = "按 Enter 新起一段时，在段内行距上增加的留白";
        var sample = Ui.Text("窗前有一棵树，四季常青。\n阳光透过树叶，落在书页上。", brush: "InkBrush");
        var nextParagraph = Ui.Text("新的一天。 A new day.", brush: "InkBrush");
        sample.TextWrapping = nextParagraph.TextWrapping = TextWrapping.Wrap;
        sample.Margin = new Thickness(80, Metrics.SpaceXs, 0, 0);
        typography.Children.Add(sample);
        typography.Children.Add(nextParagraph);
        void UpdateSample()
        {
            sample.FontFamily = nextParagraph.FontFamily = NoteTypography.ReadingFont((int)size.Value, (int)gap.Value);
            sample.FontSize = nextParagraph.FontSize = size.Value;
            nextParagraph.Margin = new Thickness(80, paragraphGap.Value, 0, 3);
        }
        UpdateSample();
        size.ValueChanged += (_, _) => UpdateSample();
        gap.ValueChanged += UpdateSpacing;
        paragraphGap.ValueChanged += UpdateSpacing;
        void UpdateSpacing(object sender, RoutedPropertyChangedEventArgs<double> args)
        {
            UpdateSample();
            PreviewSpacing = new NoteSpacing((int)gap.Value, (int)paragraphGap.Value);
            SpacingChanged?.Invoke(PreviewSpacing);
        }
        radius = Scale(typography, "圆角", theme.Radius, 0, 24, " px");
        padding = Scale(typography, "清单行留白", theme.Padding, 2, 14, " px");

        var desktop = SettingsChrome.Group(general, "桌面和便签");
        startup = AddCheck(desktop, "登录 Windows 后自动显示便签", startWithWindows);
        defaultPinned = AddCheck(desktop, "新建文本便签默认置顶", preferences.DefaultTextNotePinned);
        var display = SettingsChrome.Group(general, "清单显示");
        showCompleted = AddCheck(display, "在清单中显示已完成待办", preferences.ShowCompleted);
        animations = AddCheck(display, "启用界面动画", preferences.AnimationsEnabled);

        var storage = SettingsChrome.Group(data, "数据文件夹");
        workingDirectory = AddWorkingDirectory(storage, currentDirectory, defaultDirectory);
        var dataActions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        dataActions.Children.Add(Ui.Button("打开数据文件夹", openFolder));
        dataActions.Children.Add(Ui.Button("打开任务文件", openTasks));
        foreach (Button action in dataActions.Children)
            action.MinHeight = Metrics.SizeButtonH;
        Button? cleanButton = null;
        cleanButton = Ui.Button("清理未引用附件", async () =>
        {
            if (!ConfirmDialog.Ask(this, "清理未引用附件",
                    "附件目录里没有被任何任务引用的文件会被移到系统回收站，可以从回收站还原。", "移到回收站").Confirmed)
                return;
            if (cleanButton is not null)
                cleanButton.IsEnabled = false;
            try
            {
                var result = await cleanAttachments();
                if (!IsLoaded)
                    return;
                if (result.Error is { } error)
                    ShowError(error);
                else
                    ShowInfo(result.Removed == 0
                        ? "没有未引用的附件。"
                        : "已清理 " + result.Removed + " 个未引用附件，释放 " + FormatBytes(result.Bytes) + "，可在回收站还原。");
            }
            catch (Exception ex)
            {
                if (IsLoaded)
                    ShowError("清理失败：" + ex.Message);
            }
            finally
            {
                if (cleanButton is not null)
                    cleanButton.IsEnabled = true;
            }
        });
        storage.Children.Add(dataActions);
        var maintenance = SettingsChrome.Group(data, "附件维护");
        cleanButton.MinHeight = Metrics.SizeButtonH;
        cleanButton.HorizontalAlignment = HorizontalAlignment.Left;
        maintenance.Children.Add(cleanButton);
        var product = SettingsChrome.Group(about, "寒淋待办");
        string? version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3);
        product.Children.Add(Ui.Text($"版本 {version}", 13, "MutedBrush"));
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ThirdPartyNotices"))
        {
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                var notices = Ui.Text(reader.ReadToEnd(), 12, "MutedBrush");
                notices.TextWrapping = TextWrapping.Wrap;
                product.Children.Add(new Expander { Header = "编辑器第三方许可", Content = notices });
            }
        }
        var shortcuts = SettingsChrome.Group(about, "快捷键");
        shortcuts.Children.Add(new TextBlock
        {
            Text = "Ctrl+Alt+T   新建待办\nCtrl+Alt+Y   新建文本便签\nCtrl+F   搜索待办\nCtrl+,   打开设置\nCtrl+Z   撤销窗口移动或缩放\nCtrl+Y   重做窗口移动或缩放",
            TextWrapping = TextWrapping.Wrap, LineHeight = 21
        });

        message.TextWrapping = TextWrapping.Wrap;
        message.Visibility = Visibility.Collapsed;
        message.Margin = new Thickness(0, 0, 0, 8);
        message.VerticalAlignment = VerticalAlignment.Center;
        var buttons = new StackPanel();
        var saveButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Ui.Button("取消", Close);
        cancel.MinWidth = Metrics.SizeButtonW;
        cancel.Height = Metrics.SizeButtonH;
        cancel.Margin = new Thickness(0, 0, Metrics.SpaceSm, 0);
        cancel.SetResourceReference(Control.BorderBrushProperty, "EdgeBrush");
        saveButtons.Children.Add(cancel);
        var apply = Ui.Button("保存", () =>
        {
            if (!TryDimension(width.Text, out int newWidth))
            {
                ShowFieldError(width, "请输入有效的宽度。");
                return;
            }
            if (!TryDimension(height.Text, out int newHeight))
            {
                ShowFieldError(height, "请输入有效的高度。");
                return;
            }
            var updated = new NoteTheme
            {
                Accent = accent.Text.Trim(),
                Surface = surface.Text.Trim(),
                ColorMode = (NoteColorMode)colorMode.SelectedIndex,
                Font = SelectedBodyFont,
                LineGap = (int)gap.Value,
                ParagraphGap = (int)paragraphGap.Value,
                TitleFont = titleFont.SelectedIndex switch
                {
                    1 => NoteTitleFont.SimSun,
                    2 => NoteTitleFont.YueHei,
                    3 => NoteTitleFont.SourceHanSans,
                    _ => NoteTitleFont.YaHei
                },
                Size = (int)size.Value,
                Radius = (int)radius.Value,
                Padding = (int)padding.Value,
                Width = newWidth,
                Height = newHeight,
                Scale = (int)zoom.Value
            };
            if (!NoteTheme.IsColor(updated.Accent) || !NoteTheme.IsColor(updated.Surface))
            {
                ShowFieldError(!NoteTheme.IsColor(updated.Accent) ? accent : surface,
                    "请输入 # 加六位颜色值，也可以点击色块选择。");
                return;
            }
            string? error = save(preferences with
            {
                Theme = updated.Normalize(), ShowCompleted = showCompleted.IsChecked == true,
                AnimationsEnabled = animations.IsChecked == true, DefaultTextNotePinned = defaultPinned.IsChecked == true
            }, startup.IsChecked == true, workingDirectory.Text);
            if (error is null)
                Close();
            else
                ShowError(error);
        }, primary: true);
        void ShowFieldError(TextBox input, string error)
        {
            ShowError(error);
            tabs.SelectedIndex = 1;
            tabs.UpdateLayout();
            input.Focus();
            input.SelectAll();
            input.BringIntoView();
        }
        apply.IsDefault = true;
        apply.MinWidth = Metrics.SizeButtonW;
        apply.Height = Metrics.SizeButtonH;
        saveButtons.Children.Add(apply);
        buttons.Children.Add(message);
        buttons.Children.Add(saveButtons);
        var footer = SettingsChrome.Footer(buttons);
        // DockPanel must measure the footer before its fill child, but Tab visits it last.
        KeyboardNavigation.SetTabNavigation(footer, KeyboardNavigationMode.Local);
        tabs.TabIndex = 0;
        DockPanel.SetDock(footer, Dock.Bottom);
        frame.Children.Add(footer);
        frame.Children.Add(tabs);
        SourceInitialized += (_, _) => PlaceOnScreen(screen);
        Loaded += (_, _) => (tabs.SelectedItem as TabItem)?.Focus();
    }

    private void PlaceOnScreen(Forms.Screen screen)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var work = screen.WorkingArea;
        // Move the HWND to the chosen monitor before reading its scale.
        Native.SetWindowPos(hwnd, IntPtr.Zero, work.Left, work.Top, 0, 0,
            Native.NoSize | Native.NoZOrder | Native.NoActivate);
        uint dpi = Native.GetDpiForWindow(hwnd);
        double scale = dpi == 0 ? 1 : dpi / 96.0;
        Width = Math.Min(Metrics.SizeSettingsW, Math.Max(1, work.Width / scale - 24));
        Height = Math.Min(Metrics.SizeSettingsH, Math.Max(1, work.Height / scale - 24));
        int width = (int)Math.Round(Width * scale);
        int height = (int)Math.Round(Height * scale);
        Native.SetWindowPos(hwnd, IntPtr.Zero, work.Left + (work.Width - width) / 2,
            work.Top + (work.Height - height) / 2, width, height, Native.NoZOrder | Native.NoActivate);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !e.Handled)
        {
            e.Handled = true;
            Close();
            return;
        }
        base.OnKeyDown(e);
    }

    private static StackPanel SectionContent() => new() { Margin = new Thickness(0, 12, 4, 2) };

    private static CheckBox AddCheck(Panel parent, string title, bool value)
    {
        var check = new CheckBox { Content = title, IsChecked = value, Margin = new Thickness(0, 0, 0, 8) };
        check.SetResourceReference(StyleProperty, "SettingsCheck");
        check.AutomationName(title);
        parent.Children.Add(check);
        return check;
    }

    private static void AddSection(TabControl tabs, string name, StackPanel fields)
    {
        var scroll = new ScrollViewer
        {
            Content = fields,
            IsTabStop = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        scroll.SetResourceReference(StyleProperty, "NoteScroll");
        var item = new TabItem { Header = name, Content = scroll };
        item.AutomationName(name);
        item.SetResourceReference(StyleProperty, "SettingsTab");
        tabs.Items.Add(item);
    }

    private TextBox AddWorkingDirectory(StackPanel data, string currentDirectory, string? defaultDirectory)
    {
        var input = Ui.Input("数据文件夹", currentDirectory);
        input.IsReadOnly = defaultDirectory is null;
        input.ToolTip = "存放 todo.md 的文件夹";
        var row = new Grid();
        row.ColumnDefinitions.Add(new());
        row.Children.Add(input);
        if (defaultDirectory is not null)
        {
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var choose = Ui.Button("选择…", () =>
            {
                var dialog = new OpenFolderDialog { Title = "选择工作目录" };
                if (Directory.Exists(input.Text.Trim()))
                    dialog.InitialDirectory = input.Text.Trim();
                if (dialog.ShowDialog(this) == true)
                    input.Text = dialog.FolderName;
            });
            Grid.SetColumn(choose, 1);
            row.Children.Add(choose);
            var reset = Ui.Button("默认", () => input.Text = defaultDirectory);
            reset.ToolTip = "使用 EXE 旁的 data 文件夹";
            Grid.SetColumn(reset, 2);
            row.Children.Add(reset);
        }
        data.Children.Add(row);
        var help = Ui.Text(defaultDirectory is null ? "由启动参数指定。"
            : "已有 todo.md 时直接读取，否则复制当前任务文件和可用的附件副本。", 12, "MutedBrush");
        help.TextWrapping = TextWrapping.Wrap;
        help.Margin = new Thickness(0, 4, 0, 0);
        data.Children.Add(help);
        return input;
    }

    public void FollowWindowGeometry(NotePreferences preferences)
    {
        var theme = preferences.Theme;
        bool locked = preferences.Locked;
        if (locked || width.Text == DimensionText(displayedWidth))
            width.Text = DimensionText(theme.Width);
        if (locked || height.Text == DimensionText(displayedHeight))
            height.Text = DimensionText(theme.Height);
        if (locked || (int)zoom.Value == displayedScale)
            zoom.Value = theme.Scale;
        displayedWidth = theme.Width;
        displayedHeight = theme.Height;
        displayedScale = theme.Scale;
        width.IsEnabled = height.IsEnabled = zoom.IsEnabled = !locked;
        sizeLockHint.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
    }

    private static UniformGrid FieldRow()
    {
        // Leave a half gutter on each field and align the outside edges with the card.
        double inset = Metrics.SpaceMd / 2.0;
        var fields = new UniformGrid { Columns = 2, Margin = new Thickness(-inset, 0, -inset, 0) };
        fields.SizeChanged += (_, args) =>
        {
            if (args.WidthChanged)
                fields.Columns = args.NewSize.Width - Metrics.SpaceMd < Metrics.SizeFormStack ? 1 : 2;
        };
        return fields;
    }

    private static void AddField(Panel group, string label, FrameworkElement control)
    {
        double inset = Metrics.SpaceMd / 2.0;
        var stack = new StackPanel { Margin = new Thickness(inset, 0, inset, Metrics.SpaceXs) };
        stack.Children.Add(Ui.Text(label, 13, "MutedBrush"));
        control.Margin = new Thickness(0, 3, 0, 0);
        stack.Children.Add(control);
        group.Children.Add(stack);
    }

    private static FontPicker AddPicker(Panel group, string label, int index,
        FontFamily[]? families, params string[] options)
    {
        var picker = new FontPicker(options, families, index);
        picker.AutomationName(label);
        AddField(group, label, picker);
        return picker;
    }

    private static TextBox AddDimension(Panel group, string label, int value)
    {
        var input = Ui.Input(label, DimensionText(value));
        input.MaxLength = 5;
        AddField(group, label, input);
        return input;
    }

    private string SelectedBodyFont => font.SelectedIndex switch
    {
        1 => NoteFonts.SimSun,
        2 => NoteFonts.YueHei,
        3 => NoteFonts.SourceHanSans,
        _ => NoteFonts.YaHei
    };

    private static int FontIndex(string font) => font switch
    {
        NoteFonts.SimSun => 1,
        NoteFonts.YueHei => 2,
        NoteFonts.SourceHanSans => 3,
        _ => 0
    };

    private static int TitleIndex(NoteTitleFont font) => font switch
    {
        NoteTitleFont.SimSun => 1,
        NoteTitleFont.YueHei => 2,
        NoteTitleFont.SourceHanSans => 3,
        _ => 0
    };

    private static string DimensionText(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string FormatBytes(long bytes) => bytes >= 1024 * 1024
        ? (bytes / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " MB"
        : bytes >= 1024
            ? (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB"
            : bytes + " B";

    private static bool TryDimension(string value, out int dimension) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out dimension)
        && dimension is > 0 and <= NoteTheme.MaximumDimension;

    private void ShowError(string text) => ShowMessage(text, "OverdueBrush", AutomationLiveSetting.Assertive);

    private void ShowInfo(string text) => ShowMessage(text, "InkBrush", AutomationLiveSetting.Polite);

    private void ShowMessage(string text, string brush, AutomationLiveSetting priority)
    {
        message.SetResourceReference(TextBlock.ForegroundProperty, brush);
        AutomationProperties.SetLiveSetting(message, priority);
        message.Text = text;
        message.Visibility = Visibility.Visible;
        message.BringIntoView();
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(message)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private TextBox ColorField(Panel group, string label, string value)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var input = Ui.Input(label, value);
        input.MaxLength = 7;
        var chip = Ui.Button("选择" + label, () =>
        {
            string current = NoteTheme.IsColor(input.Text) ? input.Text : value;
            var picker = new SettingsColorPicker(this, "选择" + label, Ui.ColorFrom(current));
            if (picker.ShowDialog() == true)
                input.Text = picker.Selection;
        });
        chip.Width = 54;
        chip.SetResourceReference(Control.BorderBrushProperty, "EdgeBrush");
        chip.Content = new Border { Width = 24, Height = 14, CornerRadius = new CornerRadius(3) };
        chip.ToolTip = "选择" + label;
        void UpdateChip()
        {
            ((Border)chip.Content).Background = Ui.Brush(Ui.ColorFrom(NoteTheme.IsColor(input.Text) ? input.Text : value));
        }
        input.TextChanged += (_, _) => UpdateChip();
        UpdateChip();
        Grid.SetColumn(chip, 1);
        row.Children.Add(input);
        row.Children.Add(chip);
        AddField(group, label, row);
        return input;
    }

    private static Slider Scale(Panel fields, string label, int initial, int minimum, int maximum, string unit, int step = 1,
        Func<double, double>? format = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
        var title = Ui.Text(label, 13, "InkBrush");
        title.Width = 80;
        title.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(title, Dock.Left);
        row.Children.Add(title);
        string Display(double value) => (format?.Invoke(value) ?? value).ToString("0.##", CultureInfo.InvariantCulture) + unit;
        var amount = Ui.Text(Display(initial), 13, "MutedBrush");
        amount.Width = format is null ? 43 : 65;
        amount.TextAlignment = TextAlignment.Right;
        amount.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(amount, Dock.Right);
        row.Children.Add(amount);
        var slider = new Slider
        {
            Minimum = minimum, Maximum = maximum, Value = initial,
            TickFrequency = step, IsSnapToTickEnabled = true, SmallChange = step
        };
        slider.SetResourceReference(StyleProperty, "SettingsSlider");
        AutomationProperties.SetItemStatus(slider, amount.Text);
        slider.ValueChanged += (_, _) =>
        {
            amount.Text = Display(slider.Value);
            AutomationProperties.SetItemStatus(slider, amount.Text);
        };
        slider.AutomationName(label);
        row.Children.Add(slider);
        fields.Children.Add(row);
        return slider;
    }

}
