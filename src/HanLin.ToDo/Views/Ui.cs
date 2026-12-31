using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using HanLin.Base;

namespace HanLin.ToDo;

internal static partial class Ui
{
    public const int FastMotion = Metrics.MotionFast;
    private static readonly Lazy<FontFamily?> YueHei = new(() => Fonts.SystemFontFamilies.FirstOrDefault(family =>
        (family.Source is "MF YueHei (Noncommercial)" or "造字工房悦黑（非商用）") &&
        new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal)
            .TryGetGlyphTypeface(out var face) && face.Weight == FontWeights.Normal &&
        face.StyleSimulations == StyleSimulations.None));
    private static ToolTip? openTip;

    static Ui()
    {
        // Include editable combo boxes and lazily created inputs. Custom row
        // and document menus already have a ContextMenu and take precedence.
        EventManager.RegisterClassHandler(typeof(TextBox), ContextMenuService.ContextMenuOpeningEvent,
            new ContextMenuEventHandler(OnInputMenuOpening));
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.Primitives.ScrollBar),
            ContextMenuService.ContextMenuOpeningEvent, new ContextMenuEventHandler(OnScrollMenuOpening));
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent,
            new RoutedEventHandler((sender, _) => openTip = (ToolTip)sender));
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.ClosedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (ReferenceEquals(openTip, sender))
                    openTip = null;
            }));
        // A scroll clip resets ClearType on layered windows. Opt the content back in after the clip.
        EventManager.RegisterClassHandler(typeof(ScrollContentPresenter), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                var presenter = (ScrollContentPresenter)sender;
                if (TextOptions.GetTextRenderingMode(presenter) == TextRenderingMode.ClearType &&
                    VisualTreeHelper.GetChildrenCount(presenter) > 0)
                    RenderOptions.SetClearTypeHint(VisualTreeHelper.GetChild(presenter, 0), ClearTypeHint.Enabled);
            }));
        EventManager.RegisterClassHandler(typeof(ScrollViewer), ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler((sender, args) =>
            {
                if (ReferenceEquals(sender, args.OriginalSource) &&
                    (args.VerticalChange != 0 || args.HorizontalChange != 0))
                    DismissToolTip((ScrollViewer)sender);
            }));
    }

    public static void DismissToolTip(FrameworkElement scope)
    {
        if (openTip is { IsOpen: true, PlacementTarget: FrameworkElement target } tip &&
            (target == scope || scope.IsAncestorOf(target)))
            tip.IsOpen = false;
    }

    public static bool HasSourceHanSans { get; } =
        Fonts.SystemFontFamilies.Any(family => family.Source == NoteFonts.SourceHanSans);

    public static bool HasYueHei => YueHei.Value is not null;

    public static FontFamily Resolve(string font) => font switch
    {
        NoteFonts.YueHei => YueHei.Value ?? new FontFamily(NoteFonts.YaHei),
        NoteFonts.SourceHanSans when !HasSourceHanSans => new FontFamily(NoteFonts.YaHei),
        _ => new FontFamily(font)
    };
    public static bool AnimationsEnabled { get; set; } = true;
    public static bool MotionEnabled => AnimationsEnabled && SystemParameters.ClientAreaAnimation && SystemParameters.UIEffects;

    /// <summary>主题每换一次就 +1；缓存下来的样式/画刷据此判断是否失效。</summary>
    public static int ThemeVersion { get; private set; }
    public static NoteColorMode ColorMode { get; private set; }
    public static ResourceDictionary WindowPalette { get; private set; } = new();
    public static bool IsDark(NoteColorMode mode) => !SystemParameters.HighContrast && (mode switch
    {
        NoteColorMode.Dark => true,
        NoteColorMode.Light => false,
        _ => Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0
    });

    public static void SetTheme(NoteTheme theme, ResourceDictionary? palette = null)
    {
        bool dark = IsDark(theme.ColorMode);
        if (palette is null)
            ColorMode = theme.ColorMode;
        Color surface = SystemParameters.HighContrast ? SystemColors.WindowColor
            : dark ? ColorFrom("#221D1A") : ColorFrom(theme.Surface);
        Color accent = dark && theme.Accent == NoteTheme.DefaultAccent ? ColorFrom("#F09A99") : ColorFrom(theme.Accent);
        Color ink = SystemParameters.HighContrast ? SystemColors.WindowTextColor : dark ? ColorFrom("#F2EAE4") : ContrastInk(surface);
        Color Shade(string darkColor, Color lightColor) => dark ? ColorFrom(darkColor) : lightColor;
        bool pale = Luminance(surface) > 0.65;
        var resources = palette ?? new ResourceDictionary();
        var titleFont = theme.TitleFont switch
        {
            NoteTitleFont.SourceHanSans => Resolve(NoteFonts.SourceHanSans),
            NoteTitleFont.SimSun => new FontFamily(NoteFonts.SimSun),
            NoteTitleFont.YaHei => new FontFamily(NoteFonts.YaHei),
            _ => YueHei.Value
        };
        var resolvedTitle = titleFont ?? Resolve(theme.Font);
        resources["TitleFontFamily"] = resolvedTitle;
        resources["TitleFontWeight"] = resolvedTitle.Source == NoteFonts.SimSun ||
            (theme.TitleFont == NoteTitleFont.YueHei && titleFont is not null)
            ? FontWeights.Normal : resolvedTitle.Source == NoteFonts.SourceHanSans ? FontWeights.Medium : FontWeights.SemiBold;
        Brush surfaceBrush = Brush(surface);
        Brush headerBrush = new LinearGradientBrush(
            [new(Shade("#422E2A", Mix(surface, accent, 0.17)), 0), new(surface, 0.33), new(surface, 1)],
            new Point(0, 0), new Point(0.18, 1));
        resources["SurfaceBrush"] = surfaceBrush;
        resources["SettingsCanvasBrush"] = Brush(SystemParameters.HighContrast ? surface
            : ColorFrom(dark ? "#1A1614" : "#F4EFEA"));
        resources["HeaderBrush"] = headerBrush;
        resources["NoteTitleBrush"] = dark
            ? new LinearGradientBrush(ColorFrom("#422E2A"), ColorFrom("#302522"), new Point(0, 0), new Point(1, 0))
            : headerBrush;
        resources["NoteFooterBrush"] = dark ? Brush(ColorFrom("#28211E")) : surfaceBrush;
        resources["NotePaperBrush"] = dark ? Brush(ColorFrom("#1A1614")) : surfaceBrush;
        resources["FieldBrush"] = dark ? Brush(ColorFrom("#2C2420")) : surfaceBrush;
        resources["NoteOutlineBrush"] = dark ? Brush(ColorFrom("#594841")) :
            SystemParameters.HighContrast ? SystemColors.WindowTextBrush : Brushes.Transparent;
        resources["WindowOutlineBrush"] = SystemParameters.HighContrast ? SystemColors.WindowTextBrush
            : Brush(ColorFrom(dark ? "#A98277" : "#A77A72"));
        resources["DockDividerBrush"] = Brush(Mix(surface, ink, SystemParameters.HighContrast ? 0.65 : 0.24));
        resources["AccentBrush"] = Brush(accent);
        resources["NoteSelectionBrush"] = SystemParameters.HighContrast ? SystemColors.HighlightBrush
            : Brush(Shade("#704244", Mix(surface, accent, 0.46)));
        resources["NoteInlineBrush"] = Brush(Color.FromArgb(36, accent.R, accent.G, accent.B));
        resources["AccentInkBrush"] = Brush(ContrastInk(accent));
        resources["InkBrush"] = Brush(ink);
        resources["NoteTextBrush"] = resources["InkBrush"];
        resources["MutedBrush"] = Brush(Shade("#B5A49C", pale ? ColorFrom("#736460") : ink));
        resources["CheckBrush"] = Brush(Shade("#B5A49C", pale ? ColorFrom("#8F7C76") : ink));
        resources["OverdueBrush"] = Brush(dark ? ColorFrom("#FDAFAB") : pale ? ColorFrom("#93444D") : ink);
        resources["NoteLinkBrush"] = SystemParameters.HighContrast ? SystemColors.HotTrackBrush
            : Brush(ColorFrom(dark || Luminance(surface) < 0.24 ? "#FDAFAB" : "#853643"));
        resources["TintBrush"] = Brush(Shade("#392B26", Mix(surface, accent, 0.12)));
        resources["RowHoverBrush"] = Brush(Shade("#2D2521", Mix(surface, accent, 0.06)));
        resources["HoverBrush"] = Brush(Shade("#342923", Mix(surface, accent, 0.24)));
        resources["PressBrush"] = Brush(Shade("#42322C", Mix(surface, accent, 0.37)));
        resources["AccentHoverBrush"] = Brush(Mix(accent, ink, 0.09));
        resources["AccentPressBrush"] = Brush(Mix(accent, ink, 0.14));
        resources["EdgeBrush"] = Brush(Shade("#4A3C36", Mix(surface, ink, 0.15)));
        resources["LineBrush"] = Brush(Shade("#332B27", Mix(surface, ink, 0.07)));
        resources["ScrollThumbBrush"] = dark ? Brush(ColorFrom("#594841")) : resources["EdgeBrush"];
        resources["ScrollThumbHoverBrush"] = dark ? Brush(ColorFrom("#7C645B")) : resources["CheckBrush"];
        resources["TipSurfaceBrush"] = SystemParameters.HighContrast ? SystemColors.InfoBrush : surfaceBrush;
        resources["TipInkBrush"] = SystemParameters.HighContrast ? SystemColors.InfoTextBrush : resources["InkBrush"];
        resources["TipEdgeBrush"] = SystemParameters.HighContrast ? SystemColors.InfoTextBrush : resources["EdgeBrush"];
        if (palette is null)
        {
            var dictionaries = Application.Current.Resources.MergedDictionaries;
            int previousPalette = dictionaries.IndexOf(WindowPalette);
            if (previousPalette < 0)
                dictionaries.Add(resources);
            else
                dictionaries[previousPalette] = resources;
            WindowPalette = resources;
            ++ThemeVersion;
        }
    }

    public static void ConfigureText(FrameworkElement root)
    {
        root.UseLayoutRounding = true;
        root.SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(root, TextRenderingMode.ClearType);
    }

    public static void FadeDecoration(UIElement decoration, double from, double to) => Fade(decoration, from, to, 140);

    // All motion goes through these helpers so timing and easing stay consistent and
    // every animation settles on its end value instead of snapping back.
    public static void Fade(UIElement element, double from, double to, int durationMs = 150, IEasingFunction? easing = null)
    {
        if (!MotionEnabled || durationMs <= 0)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = to;
            return;
        }
        var fade = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = easing ?? new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        element.Opacity = to;
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    public static void FadeOutAndCollapse(FrameworkElement element, int durationMs = 130)
    {
        if (!MotionEnabled || durationMs <= 0)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 0;
            element.Visibility = Visibility.Collapsed;
            return;
        }
        double start = element.Opacity;
        var fade = new DoubleAnimation(start, 0, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        fade.Completed += (_, _) =>
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 0;
            element.Visibility = Visibility.Collapsed;
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    // Used for rows that just appeared: a short rise keeps the eye on the new item.
    public static void SlideFadeIn(FrameworkElement element, double offsetY = 7, int durationMs = 190)
    {
        if (!MotionEnabled || durationMs <= 0)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
            element.RenderTransform = Transform.Identity;
            return;
        }
        var slide = new TranslateTransform(0, offsetY);
        element.RenderTransform = slide;
        Fade(element, 0, 1, durationMs);
        var move = new DoubleAnimation(offsetY, 0, TimeSpan.FromMilliseconds(durationMs + 30))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        move.Completed += (_, _) =>
        {
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            slide.Y = 0;
            if (element.RenderTransform == slide)
                element.RenderTransform = Transform.Identity;
        };
        slide.BeginAnimation(TranslateTransform.YProperty, move);
    }

    // Counterpart for banners and toasts that leave the screen.
    public static void SlideFadeOut(FrameworkElement element, double offsetY = 8, int durationMs = 140, Action? finished = null)
    {
        if (!MotionEnabled || durationMs <= 0)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 0;
            finished?.Invoke();
            return;
        }
        var slide = new TranslateTransform(0, 0);
        element.RenderTransform = slide;
        int remaining = 1;
        void Done()
        {
            if (--remaining > 0)
                return;
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            if (element.RenderTransform == slide)
                element.RenderTransform = Transform.Identity;
            finished?.Invoke();
        }
        var fade = new DoubleAnimation(element.Opacity, 0, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        fade.Completed += (_, _) => Done();
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        var move = new DoubleAnimation(0, offsetY, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        move.Completed += (_, _) => Done();
        slide.BeginAnimation(TranslateTransform.YProperty, move);
    }

    // Badges and freshly attached controls grow into place with a slight overshoot.
    public static void PopIn(FrameworkElement element, double fromScale = 0.82, int durationMs = 200)
    {
        double target = element.Opacity;
        if (!MotionEnabled || durationMs <= 0)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = target;
            element.RenderTransform = Transform.Identity;
            return;
        }
        var scale = new ScaleTransform(fromScale, fromScale);
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = scale;
        var grow = new DoubleAnimation(fromScale, 1, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new BackEase { Amplitude = 0.28, EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        grow.Completed += (_, _) =>
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            if (element.RenderTransform == scale)
                element.RenderTransform = Transform.Identity;
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow.Clone());
        var fade = new DoubleAnimation(0, target, TimeSpan.FromMilliseconds(Math.Min(160, durationMs)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        fade.Completed += (_, _) =>
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = target;
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    // A quick scale bounce that confirms an action without moving any layout.
    public static void Bounce(FrameworkElement element, double fromScale = 0.7, int durationMs = 210)
    {
        if (!MotionEnabled || durationMs <= 0)
            return;
        var scale = new ScaleTransform(fromScale, fromScale);
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = scale;
        var settle = new DoubleAnimation(fromScale, 1, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        settle.Completed += (_, _) =>
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            if (element.RenderTransform == scale)
                element.RenderTransform = Transform.Identity;
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, settle);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, settle.Clone());
    }

    public static Color ColorFrom(string value) => (Color)ColorConverter.ConvertFromString(value)!;

    public static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static TextBlock Text(string text, double? size = null, string? brush = null)
    {
        var block = new TextBlock { Text = text };
        if (size is double dips)
            block.FontSize = dips;
        if (brush is not null)
            block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }

    public static TextBlock Heading(string text, double size)
    {
        var heading = Text(text, size, "InkBrush");
        heading.SetResourceReference(TextBlock.FontFamilyProperty, "TitleFontFamily");
        heading.SetResourceReference(TextBlock.FontWeightProperty, "TitleFontWeight");
        return heading;
    }

    public static Button Button(string label, Action pressed, string? icon = null, bool primary = false)
    {
        var button = new Button { Style = (Style)Application.Current.FindResource("SoftButton") };
        button.SetResourceReference(Control.ForegroundProperty, primary ? "AccentInkBrush" : "InkBrush");
        if (primary)
        {
            button.Tag = "Primary";
            button.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
        }
        if (icon is null)
            button.Content = label;
        else
        {
            button.Content = Glyph(icon);
            button.ToolTip = label;
            button.Width = button.Height = Metrics.SizeCompact;
            button.Padding = new Thickness(0);
        }
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => pressed();
        return button;
    }

    public static Button CaptionClose(string label, Action close)
    {
        var button = Button(label, close, "close");
        button.Cursor = Cursors.Arrow;
        button.VerticalAlignment = VerticalAlignment.Center;
        return button;
    }

    public static FrameworkElement Glyph(string icon)
    {
        var path = new System.Windows.Shapes.Path
        {
            Tag = icon,
            Data = GlyphGeometry(icon),
            StrokeThickness = icon == "dots" ? 2.2 : Metrics.SizePen,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Stretch = Stretch.Uniform,
            Width = Metrics.SizeIcon,
            Height = Metrics.SizeIcon
        };
        path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "MutedBrush");
        return path;
    }

    // 任务列表每行都会建图标；几何字符串解析不便宜，缓存并冻结后可跨元素共享同一个 Geometry。
    private static readonly Dictionary<string, Geometry> GlyphCache = new();

    public static Geometry GlyphGeometry(string icon)
    {
        lock (GlyphCache)
        {
            if (GlyphCache.TryGetValue(icon, out var cached))
                return cached;
            var geometry = Geometry.Parse(NoteResources.Glyph(icon));
            geometry.Freeze();
            GlyphCache[icon] = geometry;
            return geometry;
        }
    }

    public static TextBox Input(string label, string text = "")
    {
        var box = new TextBox { Text = text, Style = (Style)Application.Current.FindResource("SoftInput") };
        AutomationProperties.SetName(box, label);
        return box;
    }

    public static BitmapSource AppIcon(int? pixelSize = null)
    {
        var icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/HanLin-ToDo.ico"));
        return pixelSize is int size
            ? icon.Decoder.Frames.OrderBy(frame => Math.Abs(frame.PixelWidth - size)).First()
            : icon;
    }

    private static Color Mix(Color baseColor, Color other, double weight)
    {
        byte blend(byte first, byte second) => (byte)Math.Round(first * (1 - weight) + second * weight);
        return Color.FromRgb(blend(baseColor.R, other.R), blend(baseColor.G, other.G), blend(baseColor.B, other.B));
    }

    private static Color ContrastInk(Color color)
    {
        double luminance = Luminance(color);
        return luminance > 0.4 ? ColorFrom("#3C3C3C") : luminance >= 0.18 ? Colors.Black : Colors.White;
    }

    private static double Luminance(Color color)
    {
        static double channel(byte component)
        {
            double value = component / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return channel(color.R) * 0.2126 + channel(color.G) * 0.7152 + channel(color.B) * 0.0722;
    }
}
