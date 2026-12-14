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
    private readonly RichTextBox editor;
    private readonly TextBlock hint = Ui.Text("写点什么…", brush: "MutedBrush");
    private readonly TextBlock notice = Ui.Text("", StatusTextSize, "OverdueBrush");
    private readonly Button bold;
    private readonly Button italic;
    private readonly Button underline;
    private readonly TextBox titleInput;
    private bool committingTitle;
    private bool empty = true;

    public event Action? CloseRequested;
    public event Action? Edited;
    public Func<string, bool>? SaveTitle { get; set; }

    public TextNoteView(string title, byte[]? rtf, TextNotePart[][]? content = null) : this(new TextBox
    {
        Text = title,
        IsReadOnly = true,
        Style = (Style)Application.Current.FindResource("TextNoteCaption")
    }, rtf, content)
    {
    }

    private TextNoteView(TextBox caption, byte[]? rtf, TextNotePart[][]? content) : base(caption)
    {
        this.caption = caption;
        titleInput = new TextBox
        {
            Style = caption.Style,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxLength = 120,
            Visibility = Visibility.Collapsed
        };
        titleInput.AutomationName("文本便签标题");
        Layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        Layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        HeaderActions.Children.Add(Ui.Button("关闭文本便签", () => CloseRequested?.Invoke(), "close"));

        var paragraph = new Style(typeof(Paragraph));
        paragraph.Setters.Add(new Setter(Block.MarginProperty, new Thickness(0)));
        var document = new FlowDocument(new Paragraph())
        {
            PagePadding = new Thickness(0),
            ColumnWidth = double.PositiveInfinity
        };
        document.Resources[typeof(Paragraph)] = paragraph;
        editor = new RichTextBox(document)
        {
            Style = (Style)Application.Current.FindResource("TextNoteEditor"),
            Margin = new Thickness(11, 8, 6, 4),
            UndoLimit = 96
        };
        editor.AutomationName("便签正文");
        if (content is not null)
        {
            RestoreContent(content);
        }
        else if (rtf is { Length: > 0 })
        {
            using var stream = new MemoryStream(rtf, writable: false);
            Body.Load(stream, DataFormats.Rtf);
            ClearSourceAppearance();
        }
        editor.CaretPosition = document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        empty = DocumentIsEmpty();
        editor.IsUndoEnabled = false;
        editor.IsUndoEnabled = true;
        SetupTitleEditor();

        hint.Margin = new Thickness(11, 8, 0, 0);
        hint.IsHitTestVisible = false;
        hint.VerticalAlignment = VerticalAlignment.Top;
        var body = new Grid { Children = { editor, hint } };
        Grid.SetRow(body, 1);
        Layout.Children.Add(body);

        var formats = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        formats.VerticalAlignment = VerticalAlignment.Center;
        bold = FormatButton("加粗 (Ctrl+B)", "bold", EditingCommands.ToggleBold);
        italic = FormatButton("斜体 (Ctrl+I)", "italic", EditingCommands.ToggleItalic);
        underline = FormatButton("下划线 (Ctrl+U)", "underline", EditingCommands.ToggleUnderline);
        formats.Children.Add(bold);
        formats.Children.Add(italic);
        formats.Children.Add(underline);
        formats.Children.Add(Ui.Button("插入图像", ChooseImage, "image"));
        var footer = new DockPanel();
        DockPanel.SetDock(ResizeGrip, Dock.Right);
        DockPanel.SetDock(formats, Dock.Left);
        footer.Children.Add(ResizeGrip);
        footer.Children.Add(formats);
        notice.VerticalAlignment = VerticalAlignment.Center;
        notice.TextTrimming = TextTrimming.CharacterEllipsis;
        notice.Margin = new Thickness(5, 0, 0, 0);
        footer.Children.Add(notice);
        var footerBand = MakeFooter(footer);
        Grid.SetRow(footerBand, 2);
        Layout.Children.Add(footerBand);

        SetupEditMenu(editor);
        editor.AllowDrop = true;
        editor.PreviewDragOver += PreviewFileDrop;
        editor.PreviewDrop += DropFiles;
        editor.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OpenInline), true);
        CommandManager.AddPreviewCanExecuteHandler(editor, (_, args) =>
        {
            if (args.Command != ApplicationCommands.Paste || !Clipboard.ContainsFileDropList())
                return;
            args.CanExecute = true;
            args.Handled = true;
        });
        CommandManager.AddPreviewExecutedHandler(editor, (_, args) =>
        {
            if (args.Command != ApplicationCommands.Paste || !Clipboard.ContainsFileDropList() ||
                Clipboard.GetDataObject() is not { } clipboard)
                return;
            var paths = ClipboardPaths(clipboard);
            if (paths.Length == 0)
                return;
            args.Handled = true;
            InsertLinks(paths);
        });
        DataObject.AddPastingHandler(editor, (_, args) =>
        {
            if (!args.IsDragDrop && ClipboardPaths(args.DataObject) is { Length: > 0 } paths)
            {
                args.CancelCommand();
                InsertLinks(paths);
                return;
            }
            // Notes accept text from the clipboard. Formatting stays under the editor's controls.
            if (args.IsDragDrop || !args.DataObject.GetDataPresent(DataFormats.UnicodeText, autoConvert: true))
            {
                args.CancelCommand();
                return;
            }
            args.DataObject = new DataObject(DataFormats.UnicodeText,
                args.DataObject.GetData(DataFormats.UnicodeText, autoConvert: true) as string ?? "");
            args.FormatToApply = DataFormats.UnicodeText;
        });
        editor.TextChanged += (_, _) => Edited?.Invoke();
        editor.IsKeyboardFocusWithinChanged += (_, _) => RefreshHint(
            !editor.IsKeyboardFocusWithin ? DocumentIsEmpty() : empty);
        editor.SelectionChanged += (_, _) => RefreshFormats();
        editor.AddHandler(CommandManager.ExecutedEvent, new ExecutedRoutedEventHandler((_, args) =>
        {
            // The typing style can change with an empty selection, without changing the document yet.
            if (args.Command == EditingCommands.ToggleBold || args.Command == EditingCommands.ToggleItalic ||
                args.Command == EditingCommands.ToggleUnderline)
                RefreshFormats();
        }), handledEventsToo: true);
        RefreshHint(empty);
        RefreshFormats();
    }

    private TextRange Body => new(editor.Document.ContentStart, editor.Document.ContentEnd);

    public void Apply(NotePreferences preferences) => ApplyAppearance(preferences);

    public void SetTitle(string text)
    {
        caption.Text = text;
        RefreshCaptionTip();
    }

    private void RefreshCaptionTip()
    {
        var tip = Ui.Text(caption.Text + "\n双击修改标题");
        tip.MaxWidth = 280;
        tip.TextWrapping = TextWrapping.Wrap;
        caption.ToolTip = tip;
    }

    private void SetupTitleEditor()
    {
        caption.AutomationName("便签标题");
        RefreshCaptionTip();
        SetupEditMenu(caption);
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

    public void FocusEditor() => editor.Focus();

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

    private void RefreshHint(bool isEmpty)
    {
        empty = isEmpty;
        hint.Visibility = empty && !editor.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
    }

    private Button FormatButton(string label, string icon, RoutedCommand command)
    {
        var button = Ui.Button(label, () => Dispatcher.BeginInvoke(new Action(FocusEditor)), icon);
        button.Command = command;
        button.CommandTarget = editor;
        return button;
    }

    private void RefreshFormats()
    {
        var selection = editor.Selection;
        SetFormat(bold, Equals(selection.GetPropertyValue(TextElement.FontWeightProperty), FontWeights.Bold));
        SetFormat(italic, Equals(selection.GetPropertyValue(TextElement.FontStyleProperty), FontStyles.Italic));
        SetFormat(underline, selection.GetPropertyValue(Inline.TextDecorationsProperty) is TextDecorationCollection decorations
            && decorations.Any(decoration => decoration.Location == TextDecorationLocation.Underline));
    }

    private static void SetFormat(Button button, bool active)
    {
        if (active)
            button.SetResourceReference(Control.BackgroundProperty, "TintBrush");
        else
            button.Background = Brushes.Transparent;
    }

    private static ContextMenu SetupEditMenu(TextBoxBase target)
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
        if (!target.IsReadOnly)
        {
            Add("撤销", ApplicationCommands.Undo);
            Add("重做", ApplicationCommands.Redo);
            menu.Items.Add(new Separator { Style = (Style)Application.Current.FindResource("SoftMenuDivider") });
            Add("剪切", ApplicationCommands.Cut);
        }
        Add("复制", ApplicationCommands.Copy, "copy");
        if (!target.IsReadOnly)
            Add("粘贴", ApplicationCommands.Paste);
        Add("全选", ApplicationCommands.SelectAll);
        target.ContextMenu = menu;
        target.ContextMenuOpening += (_, args) =>
        {
            if (menu.IsOpen)
                return;
            args.Handled = true;
            menu.PlacementTarget = target;
            menu.Placement = args.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint;
            menu.IsOpen = true;
        };
        return menu;
    }

    private void ClearSourceAppearance()
    {
        foreach (var paragraph in editor.Document.Blocks.OfType<Paragraph>())
        {
            paragraph.ClearValue(Block.MarginProperty);
            ClearAppearance(paragraph);
            foreach (var inline in paragraph.Inlines)
                ClearAppearance(inline);
        }

        static void ClearAppearance(TextElement element)
        {
            element.ClearValue(TextElement.FontFamilyProperty);
            element.ClearValue(TextElement.FontSizeProperty);
            element.ClearValue(TextElement.ForegroundProperty);
            element.ClearValue(TextElement.BackgroundProperty);
            if (element is Span span)
                foreach (Inline child in span.Inlines)
                    ClearAppearance(child);
        }
    }
}
