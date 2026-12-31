using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Emoji.Wpf;
using Markdig.Syntax.Inlines;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using System.Diagnostics;
using System.ComponentModel;
using ICSharpCode.AvalonEdit.Rendering;
using TextBlock = System.Windows.Controls.TextBlock;

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor : TextEditor
{
    private readonly Dictionary<string, NoteHeading> headings = new();
    private NoteSpacing spacing;
    internal NoteTypography Typography { get; private set; }

    private NoteHeading Heading(string style)
    {
        if (!headings.TryGetValue(style, out var heading))
            headings[style] = heading = Typography.Heading(style);
        return heading;
    }

    internal void ApplyTypography(NoteTypography typography, NoteSpacing next)
    {
        ResizingRows.Clear();
        if (Typography != typography) activeRow = null;
        if (Typography.Scale != typography.Scale || Typography.Dpi != typography.Dpi) headings.Clear();
        if (Typography.Size != typography.Size || spacing.LineGap != next.LineGap)
        {
            FontFamily = NoteTypography.ReadingFont(typography.Size, next.LineGap);
            if (activeRow != null)
                foreach (var border in activeRow.Children.OfType<Border>())
                    if (border.Child is NoteTableCell cell) cell.FontFamily = FontFamily;
        }
        spacing = next;
        Typography = typography;
        FontSize = typography.Body;
        FontWeight = FontWeights.Normal;
        TextArea.TextView.Redraw();
    }

    private readonly Func<TextNotePart, Action<string?>, FrameworkElement> displayAttachment;
    internal TextNoteAttachmentCatalog Attachments { get; } = new();
    internal bool SourceMode
    {
        get;
        set
        {
            EndImageDrag();
            blockSelection = null;
            ResizingRows.Clear();
            activeRow = null;
            field = value;
            SyncMathLines();
            FormatChanged?.Invoke();
        }
    }
    internal int TextLength => Document.TextLength;
    private NoteMarkup? markup;
    internal event Action<TextNotePart, Action<string?>, ContextMenuEventArgs>? FileMenuRequested;
    internal event Action<TextNotePart>? FileOpenRequested;

    public TextNoteEditor(Func<TextNotePart, Action<string?>, FrameworkElement> display)
    {
        displayAttachment = display;
        WordWrap = true;
        Background = Brushes.Transparent;
        SetResourceReference(ForegroundProperty, "NoteTextBrush");
        ClearValue(FontFamilyProperty);
        ClearValue(FontSizeProperty);
        Options.EnableHyperlinks = false;
        TextArea.SelectionBorder = null;
        TextArea.SetResourceReference(ICSharpCode.AvalonEdit.Editing.TextArea.SelectionBrushProperty, "NoteSelectionBrush");
        TextArea.SelectionForeground = SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : null;
        Options.EnableEmailHyperlinks = false;
        Options.AllowScrollBelowDocument = false;
        Options.EnableTextDragDrop = false;
        // AvalonEdit disables drops on the hit surface along with internal text dragging.
        TextArea.AllowDrop = true;
        TextArea.TextView.AllowDrop = true;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Document.UndoStack.SizeLimit = 96;
        // AvalonEdit clips its own text layers inside the scroll viewport.
        foreach (UIElement layer in TextArea.TextView.Layers)
            RenderOptions.SetClearTypeHint(layer, ClearTypeHint.Enabled);
        TextArea.TextView.ElementGenerators.Insert(0, new Objects(this));
        TextArea.TextView.ElementGenerators.Insert(0, new ParagraphStarts(this));
        TextArea.TextView.LineTransformers.Add(new Colors(this));
        TextArea.TextView.QueryCursor += (_, args) =>
        {
            if (LinkAt(args.GetPosition(TextArea.TextView)) == null) return;
            args.Cursor = Cursors.Hand;
            args.Handled = true;
        };
        TextArea.TextView.MouseMove += (_, args) =>
        {
            if (args.LeftButton != MouseButtonState.Released) return;
            var target = LinkAt(args.GetPosition(TextArea.TextView))?.Symbol;
            if (!Equals(TextArea.TextView.ToolTip, target)) TextArea.TextView.ToolTip = target;
        };
        TextArea.ContextMenuOpening += (sender, args) =>
        {
            if (args.Handled || NoteTableCell.From(args.OriginalSource) != null || args.CursorLeft < 0 ||
                LinkAt(Mouse.GetPosition(TextArea.TextView))?.Link is not { } link) return;
            if (NoteTarget.TryParse(link.Url, out _)) return;
            var edit = LinkEdit(link);
            var label = NoteLink.Label(link);
            if (NoteMarkdown.LocalPath(link.Url) is { } path)
                FileMenuRequested?.Invoke(new TextNotePart(label, path), edit, args);
            else if (!IsReadOnly && !link.IsImage)
                TextNoteView.AddLinkEditItem(TextArea.ContextMenu, label, edit);
        };
        SetupSelection();
        SetupLayoutUpdates();
    }

    private void SetupLayoutUpdates()
    {
        TextArea.TextView.VisualLinesChanged += (_, _) =>
        {
            ResizingRows.Clear();
            RenderHeadings();
        };
        NoteMarkup? previous = null;
        bool wasBlank = false;
        int first = 0, last = 0, changed = 0, shift = 0, lineCount = 0;
        Document.UpdateStarted += (_, _) =>
        {
            var view = TextArea.TextView;
            if (SourceMode || markup == null || !view.VisualLinesValid || view.VisualLines.Count == 0) return;
            previous = markup;
            lineCount = Document.LineCount;
            first = view.VisualLines[0].FirstDocumentLine.LineNumber;
            last = view.VisualLines[^1].LastDocumentLine.LineNumber;
            changed = 0;
        };
        Document.Changing += (_, change) =>
        {
            if (previous != null && spacing.ParagraphGap > 0)
                wasBlank = IsBlank(Document.GetLineByOffset(change.Offset));
        };
        Document.Changed += (_, change) =>
        {
            ResetPress();
            ResizingRows.Clear();
            markup = null;
            if (!writingCell) activeRow = null;
            if (previous == null) return;
            if (changed != 0 || lineCount != Document.LineCount || change.RemovalLength + change.InsertionLength > 4096 ||
                change.RemovedText.Text.AsSpan().ContainsAny('\r', '\n') ||
                change.InsertedText.Text.AsSpan().ContainsAny('\r', '\n'))
            {
                previous = null;
                return;
            }
            changed = Document.GetLineByOffset(change.Offset).LineNumber;
            shift = change.InsertionLength - change.RemovalLength;
        };
        Document.UpdateFinished += (_, _) =>
        {
            var before = previous;
            previous = null;
            if (SourceMode) return;
            SyncMathLines();
            if (before != null && changed > 0)
                RefreshFormatting(before, first, last, changed, shift, wasBlank);
            else TextArea.TextView.Redraw();
        };
    }

    private void RefreshFormatting(NoteMarkup before, int first, int last, int changed, int shift, bool wasBlank)
    {
        // AvalonEdit invalidates the edited line. The full parse still decides whether
        // distant lines changed (e.g. a closing fence, emphasis, or reference definition).
        var current = Markup;
        var view = TextArea.TextView;
        // An explicit blank line already separates the following paragraph.
        var edited = Document.GetLineByNumber(changed);
        if (spacing.ParagraphGap > 0 && IsBlank(edited) != wasBlank &&
            edited.NextLine is { } following)
            view.Redraw(following);
        if (before.IsPlainText && current.IsPlainText) return;
        if (before.Headings.GetValueOrDefault(changed) != current.Headings.GetValueOrDefault(changed))
        {
            for (int i = changed; i < Model.Keys.Length && Model.Keys[i].Continuation; i++)
                view.Redraw(Document.GetLineByNumber(i + 1));
        }
        var oldRow = before.Tables.GetValueOrDefault(changed);
        var newRow = current.Tables.GetValueOrDefault(changed);
        NoteMarkup.Row? editedTable = null;
        if (oldRow?.Data != null && newRow?.Data != null &&
            oldRow.Table.Span.Start == newRow.Table.Span.Start &&
            oldRow.Table.Count == newRow.Table.Count && oldRow.Columns == newRow.Columns)
        {
            editedTable = newRow;
            NoteTableView.UpdateWidths(this, newRow, changed);
        }
        for (int n = first; n <= last; n++)
        {
            if (n == changed) continue;
            if (editedTable != null && current.Tables.TryGetValue(n, out var row) && row.Table == editedTable.Table) continue;
            if (!current.SameFormatting(before, n, changed, shift))
                view.Redraw(Document.GetLineByNumber(n));
        }
    }

    private NoteMarkup.Mark? LinkAt(Point point)
    {
        var view = TextArea.TextView;
        if (SourceMode || !view.VisualLinesValid || !new Rect(view.RenderSize).Contains(point) ||
            view.GetPositionFloor(point + view.ScrollOffset) is not { } position) return null;
        int offset = Document.GetOffset(position.Location);
        return LineMarks(Document.GetLineByNumber(position.Line)).FirstOrDefault(mark =>
            mark.Style == "link" && mark.Link?.IsImage != true && offset >= mark.Start && offset < mark.End);
    }

    internal TextBlock LinkLabel(string label, string target, Action activate)
    {
        var text = Ui.Text(label, FontSize, "NoteLinkBrush");
        text.FontFamily = FontFamily;
        text.BaselineOffset = TextArea.TextView.DefaultBaseline;
        text.TextWrapping = TextWrapping.Wrap;
        text.SetBinding(MaxWidthProperty, new System.Windows.Data.Binding(nameof(ActualWidth)) { Source = TextArea.TextView });
        text.ToolTip = target;
        OnClick(text, activate);
        return text;
    }

    private FrameworkElement WebLink(NoteMarkup.Mark mark)
    {
        var link = mark.Link!;
        return LinkLabel(NoteLink.Label(link), link.Url!, () => OpenLink(mark.Symbol));
    }

    internal void OpenLink(string? url)
    {
        if (NoteTarget.TryParse(url, out var target)) Follow(target);
        else if (NoteMarkdown.LocalPath(url) is { } path)
            FileOpenRequested?.Invoke(new TextNotePart(Path: path));
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (Win32Exception) { TextArea.TextView.ToolTip = "无法打开链接"; }
        }
    }

    private UIElement Marker(NoteMarkup.Mark mark, NoteHeading? heading)
    {
        if (mark.Symbol == null)
        {
            // Even a line consisting entirely of hidden delimiters must have
            // a normal baseline, otherwise its caret overlaps the previous row.
            var view = TextArea.TextView;
            var spacer = new Border { Width = 0, Height = heading?.Height ?? view.DefaultLineHeight };
            TextBlock.SetBaselineOffset(spacer, heading?.Baseline ?? view.DefaultBaseline);
            return spacer;
        }
        var symbol = Ui.Text(mark.Symbol, FontSize, "MutedBrush");
        if (mark.Symbol is "☐" or "☑")
        {
            symbol.ToolTip = mark.Symbol == "☐" ? "标为完成" : "取消完成";
            OnClick(symbol, () =>
            {
                if (!IsReadOnly) Document.Replace(mark.Start + 3, 1, mark.Symbol == "☐" ? "x" : " ");
            });
        }
        return symbol;
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_ScrollViewer") is ScrollViewer viewer)
            viewer.SetResourceReference(StyleProperty, "NoteScroll");
    }

    public static async Task PrepareEmojiAsync(Dispatcher dispatcher)
    {
        await Task.Run(() =>
        {
            _ = EmojiData.MatchOne;
            _ = EmojiData.Typeface;
        }).ConfigureAwait(false);
        if (!dispatcher.HasShutdownStarted)
            await dispatcher.InvokeAsync(() => { _ = new EmojiInline { Text = "😀" }; }, DispatcherPriority.ApplicationIdle);
    }

    internal bool CanFormat(DocumentLine line) => SourceMode ||
        (!Markup.IsCodeLine(line.LineNumber) && !Markup.Tables.ContainsKey(line.LineNumber) &&
            !Markup.MathBlocks.ContainsKey(line.LineNumber) &&
            !Markup.Formulas.Any(f => f.Multiline && f.Start <= line.EndOffset && f.End > line.Offset));

    private NoteMarkup Markup => markup ??= new NoteMarkup(Document);

    private string? ContinuedHeading(DocumentLine line) =>
        Markup.Headings.Count > 0 && Model.Keys[line.LineNumber - 1].Continuation &&
        Model.AtLine(line.LineNumber) is { Kind: BlockKind.Heading } block ? "h" + block.Level : null;

    private IEnumerable<NoteMarkup.Mark> LineMarks(DocumentLine line)
    {
        if (SourceMode) return [];
        var marks = Markup.ForLine(line);
        // Shift+Enter keeps the block identity, even where Markdown sees a new paragraph.
        if (ContinuedHeading(line) is { } style)
            return marks.Prepend(new NoteMarkup.Mark(line.Offset, line.EndOffset, style));
        return marks;
    }

    private sealed class Colors(TextNoteEditor owner) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            foreach (var mark in owner.LineMarks(line))
            {
                if (mark.End <= mark.Start) continue;
                ChangeLinePart(mark.Start, mark.End, element =>
                {
                    var props = element.TextRunProperties;
                    var face = props.Typeface;
                    switch (mark.Style)
                    {
                        case "bold":
                            props.SetTypeface(new Typeface(face.FontFamily, face.Style, FontWeights.Bold, face.Stretch));
                            break;
                        case "italic":
                            props.SetTypeface(new Typeface(face.FontFamily, FontStyles.Italic, face.Weight, face.Stretch));
                            break;
                        case "highlight":
                            props.SetBackgroundBrush((Brush)owner.FindResource("TintBrush"));
                            break;
                        case "sub":
                        case "sup":
                            props.SetFontRenderingEmSize(props.FontRenderingEmSize * 0.78);
                            props.SetBaselineAlignment(mark.Style == "sup" ? BaselineAlignment.Superscript : BaselineAlignment.Subscript);
                            break;
                        case "code":
                            props.SetBackgroundBrush((Brush)owner.FindResource("NoteInlineBrush"));
                            break;
                        case "link":
                            props.SetForegroundBrush((Brush)owner.FindResource("NoteLinkBrush"));
                            break;
                        case "underline":
                            props.SetTextDecorations(TextDecorations.Underline);
                            break;
                        case "strike":
                            props.SetTextDecorations(TextDecorations.Strikethrough);
                            break;
                        case "quote":
                        case "marker":
                            props.SetForegroundBrush((Brush)owner.FindResource("MutedBrush"));
                            break;
                        case ['h', >= '1' and <= '6']:
                            var heading = owner.Heading(mark.Style);
                            props.SetFontRenderingEmSize(heading.Size);
                            props.SetTypeface(heading.Typeface);
                            break;
                    }
                });
            }
        }
    }

    private Action<string?> LinkEdit(LinkInline link)
    {
        int start = link.Span.Start;
        string source = Document.GetText(start, link.Span.Length);
        var syntax = NoteLink.From(link, Document);
        var version = Document.Version;
        return value =>
        {
            if (Document.Version != version) return;
            string replacement = value == null ? "" : NoteTarget.TryParse(link.Url, out var target)
                ? target.Markdown(value, "?fixed") : syntax.Prefix + NoteLink.Escape(value) + syntax.Suffix;
            ReplaceLink(start, source, replacement);
        };
    }

    private void ReplaceLink(int offset, string source, string replacement)
    {
        if (IsReadOnly || offset + source.Length > TextLength ||
            Document.GetText(offset, source.Length) != source) return;
        Document.Replace(offset, source.Length, replacement);
        Select(offset + replacement.Length, 0);
        TextArea.Focus();
    }

    private sealed class Objects(TextNoteEditor owner) : VisualLineElementGenerator
    {
        private readonly SortedDictionary<int, (int Length, Func<UIElement> Create)> objects = new();
        private NoteHeading? heading;
        public override void StartGeneration(ITextRunConstructionContext context)
        {
            base.StartGeneration(context);
            objects.Clear();
            var line = context.VisualLine.FirstDocumentLine;
            heading = null;
            if (!owner.SourceMode && owner.Markup.Tables.TryGetValue(line.LineNumber, out var table))
            {
                objects[line.Offset] = (line.Length, () => NoteTableView.Create(table, owner, line));
                return;
            }
            string value = context.Document.GetText(line);
            if (value.Contains('\uE000'))
            {
                foreach (Match match in TextNoteAttachmentCatalog.Token.Matches(value))
                {
                    if (!owner.Attachments.TryGet(match.Value, out var part)) continue;
                    objects[line.Offset + match.Index] = (match.Length, () => owner.displayAttachment(part,
                        value =>
                        {
                            if (line.IsDeleted || match.Index + match.Length > line.Length) return;
                            var token = value == null ? "" : owner.Attachments.Add(part with { Text = value });
                            owner.ReplaceLink(line.Offset + match.Index, match.Value, token);
                        }));
                }
            }
            foreach (Match match in EmojiData.MatchOne.Matches(value))
            {
                objects[line.Offset + match.Index] = (match.Length, () =>
                {
                    var block = new TextBlock { FontSize = owner.FontSize };
                    block.Inlines.Add(new EmojiInline { Text = match.Value, Foreground = Brushes.Black });
                    return block;
                });
            }
            var marks = owner.LineMarks(line);
            foreach (var mark in marks)
            {
                if (mark.Style is ['h', >= '1' and <= '6']) heading = owner.Heading(mark.Style);
                if (mark.Style == "marker" && mark.End > mark.Start)
                {
                    objects[mark.Start] = (mark.End - mark.Start, () => owner.Marker(mark, heading));
                }
            }
            if (heading != null) owner.pendingHeadings.Add(context.VisualLine, heading);
            foreach (var mark in marks)
            {
                if (mark.Link is not { } link || link.Span.Length != mark.End - mark.Start) continue;
                // One visual column for the entire link, including its hidden target.
                // The document still owns the original Markdown for source mode and undo.
                if (link.IsImage && NoteImage.IsData(link.Url))
                {
                    objects[mark.Start] = (link.Span.Length, () =>
                        NoteImage.FromData(link.Url, NoteLink.Label(link)) is { } image
                            ? owner.displayAttachment(image, owner.LinkEdit(link))
                            : Ui.Text("图像无法显示", 12, "MutedBrush"));
                }
                else if (NoteMarkdown.LocalPath(link.Url) is { } path && (!link.IsImage || NoteImage.Supports(path)))
                {
                    var label = NoteLink.Label(link);
                    var part = label.Length == 0 ? NoteLink.FilePart(path) : new TextNotePart(label, path);
                    objects[mark.Start] = (link.Span.Length, () => owner.displayAttachment(part, owner.LinkEdit(link)));
                }
                else if (!link.IsImage && NoteTarget.TryParse(link.Url, out _))
                    objects[mark.Start] = (link.Span.Length, () => owner.ReferenceView(link, heading));
                else if (!link.IsImage && !string.IsNullOrEmpty(link.Url))
                    objects[mark.Start] = (link.Span.Length, () => owner.WebLink(mark));
            }
            if (!owner.SourceMode && owner.Markup.MathByLine.TryGetValue(line.LineNumber, out var items))
                foreach (var formula in items)
                    objects[formula.Start] = (formula.Raw.Length, () => owner.FormulaView(formula));
        }

        public override int GetFirstInterestedOffset(int startOffset)
        {
            foreach (int offset in objects.Keys)
                if (offset >= startOffset) return offset;
            return -1;
        }

        public override VisualLineElement ConstructElement(int offset)
        {
            var item = objects[offset];
            var inline = item.Create();
            if (inline is TextBlock text) heading?.Apply(text);
            RenderOptions.SetClearTypeHint(inline, ClearTypeHint.Enabled);
            return new InlineObjectElement(item.Length, inline);
        }
    }
}
