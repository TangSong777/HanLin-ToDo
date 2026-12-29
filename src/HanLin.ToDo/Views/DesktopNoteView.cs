using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal abstract class DesktopNoteView : Border
{
    public const int ShadowMargin = 9;
    public const int ResizeBand = 7;
    protected const int BarHeight = 42;
    protected NoteTypography TypeSizes { get; private set; } = new(NoteTheme.DefaultTextSize, 100, 1);
    private readonly Action updateHeader;
    protected static readonly Thickness BarMargin = new(10, 0, 8, 0);
    private readonly Border card;
    private readonly Border shadow;
    private readonly DesktopDockShadow dockShadow = new();
    private readonly DesktopDockDividers dockDividers = new();
    private readonly DesktopEdgeHighlight selectionOutline = new();
    private readonly Border titleBand;
    private readonly Border outline = new() { BorderThickness = new(1), IsHitTestVisible = false };
    private Border? footerBand;
    private readonly Button lockButton;
    private readonly Button pinButton;
    private readonly DesktopSnapGuide snapGuide = new();
    private NotePreferences? appearance;
    private CornerRadius? joinedCorners;

    protected Grid Layout { get; } = new();
    protected Grid CaptionArea { get; } = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
    protected StackPanel HeaderActions { get; } = new()
        { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    protected FrameworkElement ResizeGrip { get; } = Ui.Glyph("resize");

    public event Action<NoteColorMode>? ColorModeRequested;
    public event Action? LockRequested;
    public event Action? TopMostRequested;

    protected DesktopNoteView(string caption)
        : this(new TextBlock { Text = caption, TextTrimming = TextTrimming.CharacterEllipsis })
    {
    }

    protected DesktopNoteView(FrameworkElement caption)
    {
        Padding = new Thickness(ShadowMargin);
        ClipToBounds = true;
        Focusable = true;
        KeyboardNavigation.SetIsTabStop(this, false);
        Ui.ConfigureText(this);
        SetResourceReference(TextElement.ForegroundProperty, "InkBrush");

        // The shadow has its own render target so the text stays sharp.
        shadow = new Border
        {
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { Color = Colors.Black, Opacity = 0.13, BlurRadius = 15, ShadowDepth = 2 }
        };
        shadow.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        card = new Border { Child = Layout };
        card.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        var themeMenu = new ContextMenu { Style = (Style)Application.Current.FindResource("SoftMenu") };
        AddThemeItems(themeMenu);
        card.ContextMenu = themeMenu;
        RenderOptions.SetClearTypeHint(card, ClearTypeHint.Enabled);
        outline.SetResourceReference(BorderBrushProperty, "NoteOutlineBrush");
        Child = new Grid { Children = { shadow, dockShadow, card, outline, dockDividers, selectionOutline, snapGuide } };
        AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(ClearSelectionOnBlur), handledEventsToo: true);

        var header = new DockPanel { Margin = BarMargin };
        var more = OverflowButton(HeaderActions);
        DockPanel.SetDock(more, Dock.Right);
        header.Children.Add(more);
        updateHeader = () =>
        {
            bool compact = header.ActualWidth < 30 * HeaderActions.Children.Count +
                TypeSizes.Caption * (caption is TextBox ? 4 : 2) + 16;
            HeaderActions.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            more.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            CaptionArea.Margin = new Thickness(0, 0, compact ? 2 : 16, 0);
        };
        header.SizeChanged += (_, _) => updateHeader();
        DockPanel.SetDock(HeaderActions, Dock.Right);
        header.Children.Add(HeaderActions);
        pinButton = Ui.Button("置顶显示", () => TopMostRequested?.Invoke(), "pin");
        lockButton = Ui.Button("锁定此窗口的位置和尺寸", () => LockRequested?.Invoke(), "unlock");
        HeaderActions.Children.Add(pinButton);
        HeaderActions.Children.Add(lockButton);

        CaptionArea.SetResourceReference(TextElement.ForegroundProperty, "InkBrush");
        CaptionArea.SetResourceReference(TextElement.FontFamilyProperty, "TitleFontFamily");
        CaptionArea.SetResourceReference(TextElement.FontWeightProperty, "TitleFontWeight");
        TextElement.SetFontSize(CaptionArea, NoteTheme.DefaultTextSize + 4);
        caption.VerticalAlignment = VerticalAlignment.Center;
        CaptionArea.Children.Add(caption);
        header.Children.Add(CaptionArea);

        titleBand = new Border
        {
            Child = header, Height = BarHeight, BorderThickness = new Thickness(0, 0, 0, 1), Focusable = true
        };
        // The title bar receives layout shortcuts when sweeping or dragging windows.
        InputMethod.SetIsInputMethodEnabled(titleBand, false);
        KeyboardNavigation.SetIsTabStop(titleBand, false);
        titleBand.SetResourceReference(BackgroundProperty, "NoteTitleBrush");
        titleBand.SetResourceReference(BorderBrushProperty, "LineBrush");
        Layout.Children.Add(titleBand);
        PreviewMouseDown += (_, e) => FocusCues.ReleaseFocusOnBlank(this, e.OriginalSource, titleBand);

        ResizeGrip.VerticalAlignment = VerticalAlignment.Bottom;
        ResizeGrip.Margin = new Thickness(4, 0, 0, 3);
        ResizeGrip.ToolTip = "拖动调整便签大小";
    }

    protected void AddThemeItems(ContextMenu menu, bool separate = false)
    {
        if (separate)
            menu.Items.Add(new Separator { Style = (Style)Application.Current.FindResource("SoftMenuDivider") });
        foreach (var (mode, label) in new (NoteColorMode, string)[]
        {
            (NoteColorMode.System, "与系统保持一致"), (NoteColorMode.Light, "明亮"), (NoteColorMode.Dark, "暗黑")
        })
        {
            var item = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                Style = (Style)Application.Current.FindResource("SoftMenuItem")
            };
            menu.Opened += (_, _) => item.IsChecked = Ui.ColorMode == mode;
            item.Click += (_, _) => ColorModeRequested?.Invoke(mode);
            menu.Items.Add(item);
        }
    }

    protected void ApplyAppearance(NotePreferences next)
    {
        // An Explorer-owned HwndSource does not reliably invalidate app-level resources.
        // Replace the palette at the visual root so the whole window redraws in place.
        if (!ReferenceEquals(Resources, Ui.WindowPalette))
            Resources = Ui.WindowPalette;
        var previous = appearance;
        appearance = next;
        var theme = next.Theme;
        UpdateTypeSizes(theme, VisualTreeHelper.GetDpi(this));
        if (previous is null || theme.Scale != previous.Theme.Scale || theme.Radius != previous.Theme.Radius)
        {
            double bandHeight = Math.Max(32, BarHeight * theme.Scale / 100.0);
            titleBand.Height = bandHeight;
            if (footerBand != null)
                footerBand.Height = bandHeight;
            UpdateCorners();
        }
        if (theme.Font != previous?.Theme.Font)
            TextElement.SetFontFamily(this, Ui.Resolve(theme.Font));
        if (next.Locked != previous?.Locked)
        {
            ResizeGrip.Visibility = next.Locked ? Visibility.Collapsed : Visibility.Visible;
            var icon = Ui.Glyph(next.Locked ? "lock" : "unlock");
            icon.IsHitTestVisible = false;
            lockButton.Content = icon;
            if (previous is not null)
                Ui.FadeDecoration(icon, 0.55, 1);
            SetSwitch(lockButton, next.Locked, next.Locked ? "此窗口已锁定，点击解锁" : "锁定此窗口的位置和尺寸");
        }
        if (next.Pinned != previous?.Pinned)
            SetSwitch(pinButton, next.Pinned, next.Pinned ? "已置顶显示，点击取消" : "置顶显示");
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (appearance is not null)
        {
            UpdateTypeSizes(appearance.Theme, newDpi);
            RefreshTypography(appearance.Theme);
        }
    }

    protected abstract void RefreshTypography(NoteTheme theme);

    // Keep the font resources local to this window, including for independently locked notes.
    protected static TextBlock Label(string text, int size, string brush)
    {
        var label = Ui.Text(text, brush: brush);
        label.SetResourceReference(TextBlock.FontSizeProperty, $"NoteSize{size}");
        return label;
    }

    private void UpdateTypeSizes(NoteTheme theme, DpiScale dpi)
    {
        TypeSizes = new NoteTypography(theme.Size, theme.Scale, dpi.DpiScaleY);
        TextElement.SetFontSize(this, TypeSizes.Body);
        TextElement.SetFontSize(CaptionArea, TypeSizes.Caption);
        for (int size = 11; size <= 14; size++)
            Layout.Resources[$"NoteSize{size}"] = TypeSizes.At(NoteTypography.Points(size));
        updateHeader();
    }

    public void ShowSnapGuide(ResizeEdge edges, string? label = null) => snapGuide.Show(edges, label);

    // Focusing the root can leave keyboard focus on its previous editor. The chrome is a sibling.
    public void FocusChrome() => Keyboard.Focus(titleBand);

    public abstract void ShowNotice(string? message);
    public abstract void ClearNotice(string message);

    protected static Button OverflowButton(StackPanel actions)
    {
        var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("SoftMenu") };
        var more = Ui.Button("更多操作", () => menu.IsOpen = true, "dots");
        more.Width = 26;
        more.Visibility = Visibility.Collapsed;
        menu.PlacementTarget = more;
        menu.Placement = PlacementMode.Bottom;
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            foreach (Button action in actions.Children)
            {
                if (action.Visibility != Visibility.Visible) continue;
                var item = new MenuItem
                {
                    Header = action.ToolTip,
                    IsEnabled = action.IsEnabled,
                    Style = (Style)Application.Current.FindResource("SoftMenuItem")
                };
                item.Click += (_, _) => action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, action));
                menu.Items.Add(item);
            }
        };
        return more;
    }

    protected Border MakeFooter(DockPanel footer)
    {
        footer.Margin = BarMargin;
        var band = new Border { Child = footer, Height = BarHeight, BorderThickness = new Thickness(0, 1, 0, 0) };
        band.SetResourceReference(BackgroundProperty, "NoteFooterBrush");
        band.SetResourceReference(BorderBrushProperty, "LineBrush");
        footerBand = band;
        return band;
    }

    private void ClearSelectionOnBlur(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (args.OldFocus is Button { CommandTarget: TextBoxBase editor })
        {
            QueueSelectionClear(editor);
            return;
        }
        for (var element = args.OldFocus as DependencyObject; element is not null && element != this; element = InputParent(element))
        {
            if (element is not TextBoxBase input)
                continue;
            QueueSelectionClear(input);
            return;
        }
    }

    private void QueueSelectionClear(TextBoxBase input)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (input.IsKeyboardFocusWithin || Keyboard.FocusedElement is Button { CommandTarget: var target } && target == input)
                return;
            if (input.ContextMenu is { IsOpen: true } menu)
            {
                RoutedEventHandler? closed = null;
                closed = (_, _) =>
                {
                    menu.Closed -= closed;
                    QueueSelectionClear(input);
                };
                menu.Closed += closed;
                return;
            }

            if (input is TextBox { SelectionLength: > 0 } line)
                line.Select(line.CaretIndex, 0);
            else if (input is RichTextBox document && !document.Selection.IsEmpty)
                document.Selection.Select(document.CaretPosition, document.CaretPosition);
        }));
    }

    public bool IsEditingText(object? origin)
    {
        for (var element = origin as DependencyObject; element is not null && element != this; element = InputParent(element))
            if (element is TextNoteEditor or TextBoxBase { IsReadOnly: false } or ComboBox or DatePicker or PasswordBox)
                return true;
        return false;
    }

    public void SetDockAppearance(CornerRadius? corners, Geometry? silhouette = null, Geometry? clip = null,
        Matrix? transform = null, (Geometry Shape, Matrix ScreenToCard)? dividers = null)
    {
        if (joinedCorners != corners)
        {
            joinedCorners = corners;
            UpdateCorners();
        }
        shadow.Visibility = corners is null ? Visibility.Visible : Visibility.Collapsed;
        outline.Visibility = shadow.Visibility;
        dockShadow.SetShape(silhouette, clip, transform);
        dockDividers.SetShape(dividers?.Shape, dividers?.ScreenToCard);
    }

    public void ShowDockSelection(ResizeEdge edges, bool preview = false) => selectionOutline.Show(edges, preview);

    private void UpdateCorners()
    {
        var theme = appearance?.Theme ?? new NoteTheme();
        var corners = joinedCorners ?? new CornerRadius(theme.Radius);
        card.CornerRadius = outline.CornerRadius = corners;
        selectionOutline.SetCorners(corners);
        snapGuide.SetCorners(corners);
        shadow.CornerRadius = new CornerRadius(theme.Radius);
        titleBand.CornerRadius = new CornerRadius(corners.TopLeft, corners.TopRight, 0, 0);
        if (footerBand is not null)
            footerBand.CornerRadius = new CornerRadius(0, 0, corners.BottomRight, corners.BottomLeft);
    }

    private static void SetSwitch(Button button, bool active, string label)
    {
        button.ToolTip = label;
        button.AutomationName(label);
        if (active)
            button.SetResourceReference(Control.BackgroundProperty, "TintBrush");
        else
            button.Background = Brushes.Transparent;
    }

    public bool TryGetWindowDrag(object? origin, Point point, out ResizeEdge edges)
    {
        edges = ResizeEdge.None;
        if (appearance is not { Locked: false })
            return false;
        // The resize band sits on top of the editor at the card edge. Resolve
        // that hit before walking the visual tree so an editor cannot consume
        // the gesture that is clearly intended to resize the window.
        var edgeAtPoint = ResizeEdgesAt(point);
        bool inTitleBar = false;
        for (var element = origin as DependencyObject; element is not null; element = InputParent(element))
        {
            if (edgeAtPoint == ResizeEdge.None &&
                element is TextNoteEditor or ButtonBase or TextBoxBase or RangeBase or Thumb or ComboBox or DatePicker)
                return false;
            if (element == titleBand)
                inTitleBar = true;
            if (element == card)
            {
                edges = edgeAtPoint;
                return edges != ResizeEdge.None || inTitleBar;
            }
        }
        return false;
    }

    public ResizeEdge ResizeEdgesAt(Point point)
    {
        if (appearance is not { } settings)
            return ResizeEdge.None;
        double left = ShadowMargin, top = ShadowMargin;
        double right = ActualWidth - ShadowMargin, bottom = ActualHeight - ShadowMargin;
        if (!IsOnCard(point))
            return ResizeEdge.None;

        double gripBand = 25 * settings.Theme.Scale / 100.0;
        if (point.X >= right - gripBand && point.Y >= bottom - gripBand)
            return ResizeEdge.BottomRight;

        var edges = ResizeEdge.None;
        if (point.X < left + ResizeBand)
            edges |= ResizeEdge.Left;
        if (point.X > right - ResizeBand)
            edges |= ResizeEdge.Right;
        if (point.Y < top + ResizeBand)
            edges |= ResizeEdge.Top;
        if (point.Y > bottom - ResizeBand)
            edges |= ResizeEdge.Bottom;
        return edges;
    }

    public bool IsOnCard(Point point) =>
        point.X >= ShadowMargin && point.Y >= ShadowMargin &&
        point.X <= ActualWidth - ShadowMargin && point.Y <= ActualHeight - ShadowMargin;

    protected static DependencyObject? InputParent(DependencyObject element) => element switch
    {
        Visual visual => VisualTreeHelper.GetParent(visual),
        FrameworkContentElement content => ContentOperations.GetParent(content) ?? content.Parent,
        ContentElement content => ContentOperations.GetParent(content),
        _ => null
    };
}
