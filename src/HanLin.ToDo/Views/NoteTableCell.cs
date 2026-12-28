using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using Markdig.Syntax.Inlines;
using Inline = System.Windows.Documents.Inline;
using EmojiInline = Emoji.Wpf.EmojiInline;

namespace HanLin.ToDo;

internal sealed class NoteTableCell : RichTextBox
{
    internal DocumentLine Line { get; }
    internal int Column { get; }
    private readonly TextNoteEditor owner;
    internal sealed record Link(string Url, string Label, string Source)
    {
        internal InlineUIContainer Create(TextNoteEditor editor, TextPointer? anchor = null)
        {
            var text = Ui.Text(Label, editor.Typography.Secondary, "NoteLinkBrush");
            text.FontFamily = editor.FontFamily;
            text.TextWrapping = TextWrapping.Wrap;
            text.ToolTip = NoteMarkdown.LocalPath(Url) ?? Url;
            editor.OnClick(text, () => editor.OpenLink(Url));
            var inline = anchor == null ? new InlineUIContainer(text) : new InlineUIContainer(text, anchor);
            inline.Tag = this;
            return inline;
        }
    }

    internal sealed record Reference(NoteTarget Target, string Url, string Fallback, string Source)
    {
        internal InlineUIContainer Create(TextNoteEditor editor, TextPointer? anchor = null)
        {
            var view = new Border { Child = editor.ReferenceView(Target, Url, Fallback, Source) };
            var inline = anchor == null ? new InlineUIContainer(view) : new InlineUIContainer(view, anchor);
            inline.Tag = this;
            return inline;
        }
    }

    internal void RefreshReferences()
    {
        for (var p = Document.ContentStart; p != null; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart &&
                p.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer { Tag: Reference reference, Child: Border host })
                host.Child = owner.ReferenceView(reference.Target, reference.Url, reference.Fallback, reference.Source);
        }
    }

    internal NoteTableCell(TextNoteEditor editor, DocumentLine line, int column, Paragraph paragraph, FontWeight weight)
        : base(new FlowDocument(paragraph) { PagePadding = new Thickness(0) })
    {
        owner = editor;
        Line = line;
        Column = column;
        IsReadOnly = editor.IsReadOnly;
        FontFamily = editor.FontFamily;
        FontSize = editor.Typography.Secondary;
        FontWeight = weight;
        Padding = new Thickness(NoteTableView.HorizontalPadding - 2, 3, NoteTableView.HorizontalPadding - 2, 3);
        BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        FocusVisualStyle = null;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        SetResourceReference(ForegroundProperty, "NoteTextBrush");
        SetResourceReference(CaretBrushProperty, "NoteTextBrush");
        SetResourceReference(SelectionBrushProperty, "AccentBrush");
        SetResourceReference(SelectionTextBrushProperty, "NoteTextBrush");
        SelectionOpacity = 0.32;
        IsInactiveSelectionHighlightEnabled = true;
        RenderOptions.SetClearTypeHint(this, ClearTypeHint.Enabled);
        UndoLimit = 96;
        SizeChanged += (_, args) =>
        {
            if (args.WidthChanged) FitLinks();
        };
        GotKeyboardFocus += (_, _) => editor.Activate(this);
        TextChanged += (_, args) =>
        {
            if (substituting) return;
            if (args.Changes.Any(change => change.AddedLength > 0))
            {
                RenderEmoji();
                FitLinks();
            }
            editor.WriteCell(this, args.UndoAction == UndoAction.Merge);
        };
        CommandManager.AddPreviewExecutedHandler(this, OnCommand);
        CommandManager.AddPreviewCanExecuteHandler(this, (_, args) =>
        {
            if (args.Command == ApplicationCommands.Paste && !IsReadOnly)
            {
                try
                {
                    if (Clipboard.ContainsFileDropList()) args.Handled = args.CanExecute = true;
                }
                catch (System.Runtime.InteropServices.ExternalException) { }
            }
            if (args.Command == ApplicationCommands.Undo || args.Command == ApplicationCommands.Redo)
            {
                args.CanExecute = args.Command == ApplicationCommands.Undo ? owner.CanUndo : owner.CanRedo;
                args.Handled = true;
            }
        });
        DataObject.AddPastingHandler(this, (_, args) =>
        {
            if (!IsReadOnly && args.DataObject.GetData(DataFormats.UnicodeText) is string text &&
                text.Contains('\t') && owner.PasteCells(this, text))
            {
                args.CancelCommand();
                return;
            }
            if (args.DataObject.GetDataPresent(DataFormats.UnicodeText))
                args.FormatToApply = DataFormats.UnicodeText;
            else args.CancelCommand();
        });
        ContextMenuOpening += (_, args) =>
        {
            if (ContextMenu == null) return;
            if (args.OriginalSource is DependencyObject origin)
            {
                for (var node = origin; node is Visual && node != this; node = VisualTreeHelper.GetParent(node))
                    if (node is FrameworkElement { Parent: InlineUIContainer { Tag: Reference or Link } reference })
                    {
                        owner.AddCellLinkEdit(this, reference, ContextMenu, args);
                        return;
                    }
            }
            var position = args.CursorLeft < 0 ? CaretPosition : GetPositionFromPoint(Mouse.GetPosition(this), false);
            for (var inline = position?.Parent as Inline; inline != null; inline = inline.Parent as Inline)
            {
                if (inline is InlineUIContainer { Tag: Reference or Link })
                {
                    owner.AddCellLinkEdit(this, inline, ContextMenu, args);
                    return;
                }
                if (inline is not Span { Tag: NoteLink } link) continue;
                if (link.Tag is NoteLink { Prefix: "[" })
                    owner.AddCellLinkEdit(this, link, ContextMenu, args);
                break;
            }
        };
        PreviewMouseRightButtonDown += (_, _) => PrepareMenu();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key is Key.Apps or Key.F10) PrepareMenu();
        };
    }

    private bool substituting;

    private void FitLinks()
    {
        if (ActualWidth <= 0) return;
        double width = Math.Max(1, ActualWidth - Padding.Left - Padding.Right - 6);
        for (var p = Document.ContentStart; p != null; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart &&
                p.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer { Tag: Link, Child: TextBlock text })
                text.MaxWidth = width;
        }
    }

    private void RenderEmoji()
    {
        // Replace only complete sequences, from right to left so offsets remain valid.
        // WPF leaves a backward-gravity caret before newly inserted inline objects.
        substituting = true;
        try
        {
            for (var p = Document.ContentStart; p != null; p = p.GetNextContextPosition(LogicalDirection.Forward))
            {
                if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text ||
                    p.Parent is not Run run || run.Tag is CodeInline) continue;
                var matches = Emoji.Wpf.EmojiData.MatchOne.Matches(run.Text);
                foreach (Match match in matches.Reverse())
                {
                    var start = run.ContentStart.GetPositionAtOffset(match.Index);
                    var end = start.GetPositionAtOffset(match.Length);
                    bool after = CaretPosition.CompareTo(end) == 0;
                    new TextRange(start, end).Text = "";
                    var emoji = new EmojiInline(start) { Text = match.Value, Foreground = Brushes.Black };
                    if (after) CaretPosition = emoji.ElementEnd;
                }
            }
        }
        finally { substituting = false; }
    }

    internal static NoteTableCell? From(object? origin)
    {
        for (var node = origin as DependencyObject; node != null && node is not TextNoteEditor;
             node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is NoteTableCell cell) return cell;
        return null;
    }

    private void PrepareMenu()
    {
        if (ContextMenu != null) return;
        var menu = TextNoteView.SetupEditMenu(this);
        if (!IsReadOnly) owner.AddTableActions(this, menu);
    }

    private void OnCommand(object sender, ExecutedRoutedEventArgs args)
    {
        if (args.Command == ApplicationCommands.Paste && !IsReadOnly)
        {
            try
            {
                if (Clipboard.GetDataObject() is { } data && TextNoteView.ClipboardPaths(data) is { Length: > 0 } paths)
                {
                    args.Handled = true;
                    InsertFiles(paths);
                }
            }
            catch (System.Runtime.InteropServices.ExternalException) { args.Handled = true; }
            return;
        }
        if (args.Command == ApplicationCommands.Undo || args.Command == ApplicationCommands.Redo)
        {
            args.Handled = true;
            owner.UndoCell(this, args.Command == ApplicationCommands.Redo);
            return;
        }
        if (args.Command != ApplicationCommands.Copy && args.Command != ApplicationCommands.Cut) return;
        args.Handled = true;
        if (Selection.IsEmpty) return;
        string text = SelectionText(copyAddresses: true);
        // WPF includes the final paragraph terminator in SelectAll.
        if (Selection.End.CompareTo(Document.ContentEnd) == 0 && text.EndsWith("\r\n"))
            text = text[..^2];
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { return; }
        if (!IsReadOnly && args.Command == ApplicationCommands.Cut) Selection.Text = "";
    }

    private string SelectionText(bool copyAddresses = false)
    {
        var start = Selection.Start;
        var end = Selection.End;
        var text = new StringBuilder();
        for (var p = start; p != null && p.CompareTo(end) < 0; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.ElementStart ||
                p.GetAdjacentElement(LogicalDirection.Forward) is not Inline inline) continue;
            string? label = inline switch
            {
                EmojiInline emoji => emoji.Text,
                { Tag: Link link } => copyAddresses ? NoteMarkdown.LocalPath(link.Url) ?? link.Url : link.Label,
                { Tag: Reference reference } => owner.Workspace.ReferenceLabel(reference.Url, reference.Fallback),
                _ => null
            };
            if (label == null) continue;
            text.Append(new TextRange(start, p).Text).Append(label);
            start = inline.ElementEnd;
        }
        return text.Append(new TextRange(start, end).Text).ToString();
    }

    internal void InsertFiles(string[] paths)
    {
        if (!IsLoaded || Line.IsDeleted || IsReadOnly) return;
        Focus();
        using (DeclareChangeBlock())
        {
            Selection.Text = "";
            var anchor = CaretPosition;
            for (int i = 0; i < paths.Length; i++)
            {
                if (i > 0) anchor = new LineBreak(anchor).ElementEnd;
                string path = paths[i];
                var part = NoteLink.FilePart(path);
                var link = new Link(path, part.Text, NoteLink.FileMarkdown(part));
                anchor = link.Create(owner, anchor).ElementEnd;
            }
            CaretPosition = anchor.GetInsertionPosition(LogicalDirection.Forward);
        }
    }

    internal void InsertReference(NoteResult item)
    {
        if (!IsLoaded || Line.IsDeleted || IsReadOnly) return;
        Focus();
        using (DeclareChangeBlock())
        {
            var selected = SelectionText().Trim();
            string label = selected.Length > 0 ? selected.ReplaceLineEndings(" ") : item.Label;
            string url = item.Target.Url + (selected.Length > 0 ? "?fixed" : "");
            Selection.Text = "";
            var anchor = CaretPosition;
            var reference = new Reference(item.Target, url, label, "[" + NoteLink.Escape(label) + "](" + url + ")");
            var inline = reference.Create(owner, anchor);
            CaretPosition = inline.ElementEnd.GetInsertionPosition(LogicalDirection.Forward);
        }
    }

    internal void Format(string marker)
    {
        var command = marker switch
        {
            "**" => EditingCommands.ToggleBold,
            "*" => EditingCommands.ToggleItalic,
            _ => EditingCommands.ToggleUnderline
        };
        command.Execute(null, this);
    }

    internal string Markdown() => string.Join("<br><br>", Document.Blocks.OfType<Paragraph>()
        .Select(p => WriteInlines(p.Inlines)));

    private string WriteInlines(InlineCollection inlines, bool inLink = false)
    {
        var result = new StringBuilder();
        foreach (var inline in inlines)
        {
            if (inline.Tag is Link shortcut)
            {
                result.Append(shortcut.Source);
                continue;
            }
            if (inline.Tag is Reference reference)
            {
                result.Append(reference.Source);
                continue;
            }
            if (inline is EmojiInline emoji)
            {
                result.Append(emoji.Text);
                continue;
            }
            if (inline is LineBreak)
            {
                result.Append("<br>");
                continue;
            }
            if (inline is Span span)
            {
                var inner = WriteInlines(span.Inlines, inLink || span.Tag is NoteLink);
                if (inner.Length == 0) continue;
                if (span.Tag is NoteLink link)
                    inner = link.Prefix + inner + link.Suffix;
                if (span.TextDecorations == TextDecorations.Strikethrough) inner = "~~" + inner + "~~";
                result.Append(inner);
                continue;
            }
            if (inline is not Run run || run.Text.Length == 0) continue;
            string text = run.Text.ReplaceLineEndings("<br>");
            if (run.Tag is CodeInline code)
            {
                string ticks = new string('`', code.DelimiterCount);
                result.Append(ticks).Append(text).Append(ticks);
                continue;
            }
            text = inLink ? NoteLink.Escape(text) : text.Replace("\\", "\\\\").Replace("|", "\\|");
            if (run.FontWeight >= FontWeights.Bold && run.FontWeight != FontWeight) text = "**" + text + "**";
            if (run.FontStyle == FontStyles.Italic) text = "*" + text + "*";
            if (run.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true)
                text = "<u>" + text + "</u>";
            result.Append(text);
        }
        return result.ToString();
    }
}
