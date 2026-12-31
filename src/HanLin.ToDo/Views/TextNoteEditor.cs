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

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor : TextEditor
{
    private string? bodyFont;
    private int lineGap;
    internal bool UsesYueHei { get; private set; }

    internal static FontFamily CreateReadingFont(FontFamily face, int size, int gap)
    {
        // Express the extra leading in ems so headings and zoom follow the body.
        double spacing = (face.Source == NoteFonts.SourceHanSans ? 26.0 / 16 : face.LineSpacing) + (double)gap / size;
        var family = new FontFamily
        {
            LineSpacing = spacing,
            Baseline = face.Baseline + (spacing - face.LineSpacing) / 2
        };
        family.FamilyMaps.Add(new FontFamilyMap
        {
            Unicode = "0020-007E,00A0-024F,1E00-1EFF",
            Target = "Times New Roman"
        });
        family.FamilyMaps.Add(new FontFamilyMap { Target = face.Source });
        return family;
    }

    internal NoteTypography Typography { get; private set; }

    internal void ApplyTypography(NoteTheme theme, NoteTypography typography, int? previewGap = null)
    {
        ResizingRows.Clear();
        int gap = previewGap ?? theme.LineGap;
        if (bodyFont != theme.Font || Typography != typography) activeRow = null;
        if (bodyFont != theme.Font || Typography.Size != typography.Size || lineGap != gap)
        {
            bodyFont = theme.Font;
            lineGap = gap;
            var face = Ui.Resolve(theme.Font);
            UsesYueHei = Ui.IsYueHei(face);
            FontFamily = CreateReadingFont(face, typography.Size, gap);
            if (activeRow != null)
                foreach (var border in activeRow.Children.OfType<Border>())
                    if (border.Child is NoteTableCell cell) cell.FontFamily = FontFamily;
        }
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
        TextArea.TextView.VisualLinesChanged += (_, _) => ResizingRows.Clear();
        NoteMarkup? previous = null;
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
                RefreshFormatting(before, first, last, changed, shift);
            else TextArea.TextView.Redraw();
        };
    }

    private void RefreshFormatting(NoteMarkup before, int first, int last, int changed, int shift)
    {
        // AvalonEdit invalidates the edited line. The full parse still decides whether
        // distant lines changed (e.g. a closing fence, emphasis, or reference definition).
        var current = Markup;
        if (before.IsPlainText && current.IsPlainText) return;
        var view = TextArea.TextView;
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

    internal System.Windows.Controls.TextBlock LinkLabel(string label, string target, Action activate)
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

    private UIElement Marker(NoteMarkup.Mark mark)
    {
        if (mark.Symbol == null)
        {
            // Even a line consisting entirely of hidden delimiters must have
            // a normal baseline, otherwise its caret overlaps the previous row.
            var view = TextArea.TextView;
            var spacer = new Border { Width = 0, Height = view.DefaultLineHeight };
            System.Windows.Controls.TextBlock.SetBaselineOffset(spacer, view.DefaultBaseline);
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

    private IEnumerable<NoteMarkup.Mark> LineMarks(DocumentLine line) =>
        SourceMode ? [] : Markup.ForLine(line);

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
                        default:
                            props.SetFontRenderingEmSize(owner.Typography.Heading(mark.Style));
                            // SimSun has no bold face. Only explicit emphasis should synthesize bold.
                            if (owner.bodyFont != NoteFonts.SimSun && !owner.UsesYueHei)
                            {
                                var weight = owner.bodyFont == NoteFonts.SourceHanSans && Ui.HasSourceHanSans
                                    ? FontWeights.SemiBold : FontWeights.Bold;
                                props.SetTypeface(new Typeface(face.FontFamily, face.Style, weight, face.Stretch));
                            }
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
        public override void StartGeneration(ITextRunConstructionContext context)
        {
            base.StartGeneration(context);
            objects.Clear();
            var line = context.VisualLine.FirstDocumentLine;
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
                    var block = new System.Windows.Controls.TextBlock { FontSize = owner.FontSize };
                    block.Inlines.Add(new EmojiInline { Text = match.Value, Foreground = Brushes.Black });
                    return block;
                });
            }
            foreach (var mark in owner.LineMarks(line))
            {
                if (mark.Style == "marker" && mark.End > mark.Start)
                {
                    objects[mark.Start] = (mark.End - mark.Start, () => owner.Marker(mark));
                }
            }
            foreach (var mark in owner.LineMarks(line))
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
                    objects[mark.Start] = (link.Span.Length, () => owner.ReferenceView(link));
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
            RenderOptions.SetClearTypeHint(inline, ClearTypeHint.Enabled);
            return new InlineObjectElement(item.Length, inline);
        }
    }
}
