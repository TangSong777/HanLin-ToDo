using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HanLin.ToDo;

internal sealed partial class TextNoteView : DesktopNoteView
{
    private readonly TextBox caption;
    private readonly TextNoteEditor editor;
    private readonly TextBlock hint = Ui.Text("写点什么…", brush: "MutedBrush");
    private readonly TextBlock notice = Label("", 12, "OverdueBrush");
    private readonly TextBox titleInput;
    private bool committingTitle;
    private int? previewGap;

    public event Action? CloseRequested;
    public event Action? Edited;
    public Func<string, bool>? SaveTitle { get; set; }

    public TextNoteView(string title, byte[]? rtf, TextNotePart[][]? content = null,
        Guid id = default, BlockKey[]? keys = null, NoteWorkspace? workspace = null) : this(new TextBox
    {
        Text = title,
        IsReadOnly = true,
        Style = (Style)Application.Current.FindResource("TextNoteCaption")
    }, rtf, content, id, keys, workspace)
    {
    }

    private TextNoteView(TextBox caption, byte[]? rtf, TextNotePart[][]? content, Guid id, BlockKey[]? keys, NoteWorkspace? workspace) : base(caption)
    {
        this.caption = caption;
        // Preserve the full selectable name and use WPF's glyph-aware ellipsis when clipped.
        var trimmed = new TextBlock
        {
            TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        trimmed.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Text") { Source = caption });
        CaptionArea.Children.Add(trimmed);
        void UpdateCaption()
        {
            bool shorten = !caption.IsKeyboardFocusWithin && caption.Visibility == Visibility.Visible &&
                caption.ExtentWidth > caption.ViewportWidth + 0.5;
            trimmed.Visibility = shorten ? Visibility.Visible : Visibility.Collapsed;
            caption.Opacity = shorten ? 0 : 1;
        }
        caption.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => UpdateCaption()));
        caption.IsKeyboardFocusWithinChanged += (_, _) => UpdateCaption();
        caption.IsVisibleChanged += (_, _) => UpdateCaption();
        UpdateCaption();
        titleInput = new TextBox
        {
            Style = caption.Style,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxLength = 120,
            Visibility = Visibility.Collapsed
        };
        titleInput.AutomationName("文本便签标题");
        Layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        AddMetadata();
        Layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        HeaderActions.Children.Add(Ui.CaptionClose("关闭文本便签", () => CloseRequested?.Invoke()));

        editor = new TextNoteEditor(DisplayAttachment)
        {
            Margin = new Thickness(11, 5, 6, 4)
        };
        editor.AutomationName("便签正文");
        content = ReadContent(content, rtf);
        editor.Text = LoadMarkdown(content);
        editor.CaretOffset = 0;
        editor.Connect(id, keys, workspace, ShowNotice, content);
        SetupTitleEditor();

        hint.Margin = new Thickness(11, 8, 0, 0);
        hint.IsHitTestVisible = false;
        hint.VerticalAlignment = VerticalAlignment.Top;
        var body = new Grid { Children = { editor, hint } };
        body.SetResourceReference(Panel.BackgroundProperty, "NotePaperBrush");
        editor.AttachPaper(body);
        Grid.SetRow(body, 2);
        Layout.Children.Add(body);
        var formats = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        formats.Children.Add(Ui.Button("加粗 (Ctrl+B)", () => Wrap("**"), "bold"));
        formats.Children.Add(Ui.Button("斜体 (Ctrl+I)", () => Wrap("*"), "italic"));
        formats.Children.Add(Ui.Button("下划线 (Ctrl+U)", () => Wrap("<u>", "</u>"), "underline"));
        void RefreshFormats()
        {
            if (editor.Document.IsInUpdate) return;
            SetFormat((Button)formats.Children[0], editor.FormatActive("bold", "**"));
            SetFormat((Button)formats.Children[1], editor.FormatActive("italic", "*"));
            SetFormat((Button)formats.Children[2], editor.FormatActive("underline", "<u>"));
        }
        editor.FormatChanged += RefreshFormats;
        editor.TextArea.Caret.PositionChanged += (_, _) => RefreshFormats();
        editor.TextArea.SelectionChanged += (_, _) => RefreshFormats();
        editor.Document.UpdateFinished += (_, _) => RefreshFormats();
        editor.IsKeyboardFocusWithinChanged += (_, _) => RefreshFormats();
        formats.Children.Add(Ui.Button("插入图像", ChooseImage, "image"));
        formats.Children.Add(Ui.Button("行内公式 (Ctrl+M)", () => editor.InsertFormula(false), "math"));
        formats.Children.Add(sourceButton);
        formats.Children.Add(Ui.Button("插入链接或引用 (Ctrl+K)", () => Choose("文档"), "paperclip"));
        formats.Children.Add(Ui.Button("块操作 (Ctrl+/)", () => Choose("命令"), "plus"));
        sourceButton.Click += (_, _) => ToggleSource();
        var footer = new DockPanel();
        DockPanel.SetDock(ResizeGrip, Dock.Right);
        DockPanel.SetDock(formats, Dock.Left);
        footer.Children.Add(ResizeGrip);
        var more = OverflowButton(formats);
        more.Focusable = false;
        DockPanel.SetDock(more, Dock.Left);
        footer.Children.Add(more);
        footer.Children.Add(formats);
        footer.SizeChanged += (_, args) =>
        {
            bool compact = args.NewSize.Width < formats.Children.Count * 30 + 30;
            formats.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            more.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        };
        notice.VerticalAlignment = VerticalAlignment.Center;
        notice.TextTrimming = TextTrimming.CharacterEllipsis;
        notice.Margin = new Thickness(5, 0, 0, 0);
        notice.Visibility = Visibility.Collapsed;
        var footerBand = MakeFooter(footer);
        Grid.SetRow(footerBand, 3);
        Layout.Children.Add(footerBand);
        var message = new Border
        {
            Child = notice, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6),
            CornerRadius = new CornerRadius(5), IsHitTestVisible = false
        };
        message.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        message.SetBinding(VisibilityProperty, new System.Windows.Data.Binding("Visibility") { Source = notice });
        notice.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(message);

        SetupBlocks(formats);
        body.Children.Add(new TableHandles(editor, body));
        foreach (Button action in formats.Children) action.Focusable = false;
        SetupMarkdown();
        editor.TextChanged += (_, _) =>
        {
            if (chooser.IsOpen) chooser.IsOpen = false;
            RefreshHint();
            QueueIndex();
            Edited?.Invoke();
        };
        editor.IsKeyboardFocusWithinChanged += (_, _) => RefreshHint();
        RefreshHint();
    }

    internal static TextNotePart[][] ReadContent(TextNotePart[][]? content, byte[]? rtf)
    {
        if (content != null) return content;
        if (rtf is not { Length: > 0 }) return [];
        var legacy = new FlowDocument();
        using var stream = new MemoryStream(rtf, writable: false);
        new TextRange(legacy.ContentStart, legacy.ContentEnd).Load(stream, DataFormats.Rtf);
        return legacy.Blocks.OfType<Paragraph>().Select(p => CaptureInlines(p.Inlines).ToArray()).ToArray();
    }

    public void Apply(NotePreferences preferences)
    {
        ApplyAppearance(preferences);
        RefreshTypography(preferences.Theme);
    }

    internal void PreviewLineGap(NoteTheme theme, int? gap)
    {
        if (previewGap == gap) return;
        previewGap = gap;
        RefreshTypography(theme);
    }

    protected override void RefreshTypography(NoteTheme theme) => editor.ApplyTypography(theme, TypeSizes, previewGap);

    private void SetTitle(string text)
    {
        caption.Text = text;
        RefreshCaptionTip();
    }

    private void RefreshCaptionTip()
    {
        var tip = Ui.Text(caption.Text + "\n双击修改标题，可输入 2026.12.11-标题");
        tip.MaxWidth = 280;
        tip.TextWrapping = TextWrapping.Wrap;
        caption.ToolTip = tip;
    }

    private void SetupTitleEditor()
    {
        caption.AutomationName("便签标题");
        RefreshCaptionTip();
        AddThemeItems(SetupEditMenu(caption), separate: true);
        caption.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount == 2 && !IsTitleEditing)
            {
                args.Handled = true;
                BeginTitleEdit();
            }
        };
        var titleMenu = SetupEditMenu(titleInput);
        titleMenu.Closed += (_, _) => QueueTitleCommit();
        titleInput.IsKeyboardFocusWithinChanged += (_, args) =>
        {
            if (args.NewValue is false)
                QueueTitleCommit();
        };
        titleInput.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
            {
                args.Handled = true;
                CommitTitle();
            }
            else if (args.Key == Key.Escape)
            {
                args.Handled = true;
                EndTitleEdit(focusBody: true);
            }
        };
        CaptionArea.Children.Add(titleInput);
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None)
            {
                args.Handled = true;
                BeginTitleEdit();
            }
        };
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs args)
    {
        base.OnPreviewMouseDown(args);
        if (!IsTitleEditing)
            return;

        for (var element = args.OriginalSource as DependencyObject; element is not null && element != this;
            element = InputParent(element))
        {
            if (element == titleInput || element == titleInput.ContextMenu)
                return;
        }
        if (!CommitTitle(focusBody: false))
            args.Handled = true;
    }

    private void QueueTitleCommit()
    {
        if (!IsTitleEditing || committingTitle)
            return;
        // A context menu can temporarily move keyboard focus away from the title editor.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!titleInput.IsKeyboardFocusWithin && titleInput.ContextMenu is not { IsOpen: true })
                CommitTitle(focusBody: false, restoreFocusOnFailure: false);
        }));
    }

    public bool IsTitleEditing => titleInput.IsVisible;

    public void BeginTitleEdit()
    {
        if (!IsTitleEditing)
        {
            titleInput.Text = caption.Text;
            titleInput.Visibility = Visibility.Visible;
            caption.Visibility = Visibility.Hidden;
        }
        Ui.DismissToolTip(this);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!IsTitleEditing)
                return;
            titleInput.Focus();
            titleInput.SelectAll();
        }));
    }

    public bool CommitTitle(bool focusBody = true, bool restoreFocusOnFailure = true)
    {
        if (!IsTitleEditing || committingTitle)
            return true;
        committingTitle = true;
        try
        {
            if (SaveTitle?.Invoke(titleInput.Text) == false)
            {
                if (restoreFocusOnFailure)
                    titleInput.Focus();
                return false;
            }
            EndTitleEdit(focusBody);
            return true;
        }
        finally
        {
            committingTitle = false;
        }
    }

    private void EndTitleEdit(bool focusBody)
    {
        titleInput.Visibility = Visibility.Collapsed;
        caption.Visibility = Visibility.Visible;
        if (focusBody)
            FocusEditor();
    }

    public void FocusEditor() => editor.TextArea.Focus();

    public override void ShowNotice(string? message)
    {
        notice.Text = message ?? "";
        notice.ToolTip = message;
        notice.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public override void ClearNotice(string message)
    {
        if (notice.Text == message)
            ShowNotice(null);
    }

    private void RefreshHint()
    {
        hint.Visibility = editor.TextLength == 0 && !editor.IsKeyboardFocusWithin
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SetFormat(Button button, bool active)
    {
        if (active)
            button.SetResourceReference(Control.BackgroundProperty, "TintBrush");
        else
            button.Background = Brushes.Transparent;
    }

    internal static ContextMenu SetupEditMenu(Control target)
    {
        var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("SoftMenu") };
        void Add(string label, RoutedCommand command, string? icon = null)
        {
            var item = new MenuItem
            {
                Header = Ui.Text(label),
                Style = (Style)Application.Current.FindResource("SoftMenuItem"),
                Command = command,
                CommandTarget = target,
                Icon = icon is null ? null : Ui.Glyph(icon)
            };
            item.AutomationName(label);
            menu.Items.Add(item);
        }
        if (target is not TextBoxBase { IsReadOnly: true })
        {
            Add("撤销", ApplicationCommands.Undo);
            Add("重做", ApplicationCommands.Redo);
            menu.Items.Add(new Separator { Style = (Style)Application.Current.FindResource("SoftMenuDivider") });
            Add("剪切", ApplicationCommands.Cut);
        }
        Add("复制", ApplicationCommands.Copy, "copy");
        if (target is not TextBoxBase { IsReadOnly: true })
            Add("粘贴", ApplicationCommands.Paste);
        Add("全选", ApplicationCommands.SelectAll);
        target.ContextMenu = menu;
        target.ContextMenuOpening += (_, args) =>
        {
            if (args.Handled || menu.IsOpen)
                return;
            args.Handled = true;
            menu.PlacementTarget = target;
            menu.Placement = args.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint;
            menu.IsOpen = true;
        };
        return menu;
    }
}
