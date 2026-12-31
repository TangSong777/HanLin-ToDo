using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using ICSharpCode.AvalonEdit.Document;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Table = Markdig.Extensions.Tables.Table;
using TableRow = Markdig.Extensions.Tables.TableRow;
using TableCell = Markdig.Extensions.Tables.TableCell;

namespace HanLin.ToDo;

internal static class NoteTableView
{
    // Markdig creates a new table on every edit. Keep plain text measurements
    // across parses, but never retain a document, rich inline or WPF visual here.
    private sealed class Measurements
    {
        private readonly Dictionary<(FontWeight Weight, string Text), double> literals = new();
        private readonly ConditionalWeakTable<Table, double[]> tables = new();
        private (FontFamily Family, double Size, DpiScale Dpi, TextFormattingMode Mode) format;

        internal void InvalidateReferences() => tables.Clear();

        internal double[] Widths(Table table, int columns, TextNoteEditor editor)
        {
            var current = (editor.FontFamily, editor.Typography.Secondary,
                VisualTreeHelper.GetDpi(editor), TextOptions.GetTextFormattingMode(editor));
            if (!format.Equals(current))
            {
                format = current;
                tables.Clear();
                literals.Clear();
            }
            if (tables.TryGetValue(table, out var widths)) return widths;
            widths = Measure(table, columns, editor, literals);
            tables.Add(table, widths);
            return widths;
        }
    }

    private static readonly ConditionalWeakTable<TextNoteEditor, Measurements> Cache = new();
    internal static void InvalidateReferences(TextNoteEditor editor)
    {
        if (Cache.TryGetValue(editor, out var measurements)) measurements.InvalidateReferences();
    }
    internal const int HorizontalPadding = 5;
    private sealed class TableWidth : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            Math.Max(0, (double)value - TableHandles.Thickness);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
    private static readonly TableWidth AvailableWidth = new();

    private static double[] Measure(Table table, int columns, TextNoteEditor editor,
        Dictionary<(FontWeight Weight, string Text), double> literals)
    {
        var widths = Enumerable.Repeat(46d, columns).ToArray();
        var dpi = VisualTreeHelper.GetDpi(editor);
        var label = new TextBlock { FontFamily = editor.FontFamily, FontSize = editor.Typography.Secondary };
        VisualTreeHelper.SetRootDpi(label, dpi);
        TextOptions.SetTextFormattingMode(label, TextOptions.GetTextFormattingMode(editor));
        foreach (var row in table.OfType<TableRow>())
        {
            label.FontWeight = Weight(row, editor);
            for (int i = 0; i < row.Count; i++)
            {
                if (row[i] is not TableCell cell || cell.Count == 0) continue;
                string? text = editor.LayoutModel.Formulas.Count == 0 && cell.Count == 1 && cell[0] is ParagraphBlock
                    { Inline.FirstChild: LiteralInline { NextSibling: null } literal } && literal.Content.Length <= 256
                    ? literal.Content.ToString() : null;
                if (text == null || !literals.TryGetValue((label.FontWeight, text), out double width))
                {
                    label.Inlines.Clear();
                    Fill(label.Inlines, row, i, editor);
                    label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    width = label.DesiredSize.Width;
                    if (text != null && literals.Count < 4096)
                        literals[(label.FontWeight, text)] = width;
                }
                var padding = HorizontalPadding * 2 + (i == 0 ? 2 : 1);
                widths[i] = Math.Max(widths[i], Math.Ceiling(width + padding + 6));
            }
        }
        return widths;
    }

    private static FontWeight Weight(TableRow row, TextNoteEditor editor) =>
        row.IsHeader && !editor.UsesYueHei ? FontWeights.SemiBold : FontWeights.Normal;

    private static void Fill(InlineCollection target, TableRow row, int column, TextNoteEditor editor)
    {
        if (column >= row.Count || row[column] is not TableCell cell) return;
        foreach (var paragraph in cell.OfType<ParagraphBlock>())
            if (paragraph.Inline != null) Append(target, paragraph.Inline, editor);
    }

    internal static void UpdateWidths(TextNoteEditor editor, NoteMarkup.Row data, int editedLine)
    {
        // A wider or shorter edit changes the whole column, including the header.
        // Keep the other rows' RichTextBoxes, selection and IME state intact.
        var view = editor.TextArea.TextView;
        double[]? widths = null;
        double total = 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(view); i++)
        {
            if (VisualTreeHelper.GetChild(view, i) is not Grid { Tag: DocumentLine line } grid || line.IsDeleted ||
                !editor.LayoutModel.Tables.TryGetValue(line.LineNumber, out var row) || row.Table != data.Table) continue;
            if (widths == null)
            {
                widths = Cache.GetOrCreateValue(editor).Widths(data.Table, data.Columns, editor);
                total = widths.Sum();
            }
            if (line.LineNumber != editedLine && grid.MaxWidth != total)
                editor.ResizingRows[line] = grid;
            grid.MaxWidth = total;
            if (grid.ColumnDefinitions.Count == widths.Length)
                for (int j = 0; j < widths.Length; j++) grid.ColumnDefinitions[j].MaxWidth = widths[j];
        }
    }

    internal static FrameworkElement Create(NoteMarkup.Row data, TextNoteEditor editor, DocumentLine line)
    {
        if (editor.ResizingRows.Remove(line, out var resizing)) return resizing;
        var grid = editor.EditingRow(line, data) ?? new Grid { ClipToBounds = true };
        var (table, row, columns) = data;
        grid.Tag = line;
        grid.SetBinding(FrameworkElement.WidthProperty, new Binding("ActualWidth")
        {
            Source = editor.TextArea.TextView, Converter = AvailableWidth
        });
        bool last = line.LineNumber == editor.Document.GetLineByOffset(table.Span.Start).LineNumber + table.Count;
        grid.Margin = new Thickness(0, 0, 0, last ? TableHandles.Thickness : 0);
        var widths = Cache.GetOrCreateValue(editor).Widths(table, columns, editor);
        grid.MaxWidth = widths.Sum();
        if (row == null)
        {
            grid.Height = 1;
            grid.SetResourceReference(Grid.BackgroundProperty, "EdgeBrush");
            return grid;
        }
        if (grid.Children.Count > 0)
        {
            for (int i = 0; i < columns; i++) grid.ColumnDefinitions[i].MaxWidth = widths[i];
            return grid;
        }
        for (int i = 0; i < columns; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = widths[i] });
        for (int i = 0; i < columns; i++)
        {
            var paragraph = new Paragraph
            {
                Margin = new Thickness(0),
                TextAlignment = table.ColumnDefinitions.ElementAtOrDefault(i)?.Alignment switch
                {
                    TableColumnAlign.Center => TextAlignment.Center,
                    TableColumnAlign.Right => TextAlignment.Right,
                    _ => TextAlignment.Left
                }
            };
            Fill(paragraph.Inlines, row, i, editor);
            var input = new NoteTableCell(editor, line, i, paragraph, Weight(row, editor));
            var border = new Border
            {
                Child = input,
                BorderThickness = new Thickness(i == 0 ? 1 : 0, row.IsHeader ? 1 : 0, 1, 1)
            };
            border.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
            if (row.IsHeader) border.SetResourceReference(Border.BackgroundProperty, "NoteInlineBrush");
            else border.Background = Brushes.Transparent;
            input.IsKeyboardFocusWithinChanged += (_, args) =>
                border.SetResourceReference(Border.BorderBrushProperty, (bool)args.NewValue ? "AccentBrush" : "EdgeBrush");
            RenderOptions.SetClearTypeHint(border, ClearTypeHint.Enabled);
            Grid.SetColumn(border, i);
            grid.Children.Add(border);
        }
        return grid;
    }

    private static void Append(InlineCollection target, ContainerInline container, TextNoteEditor editor)
    {
        bool underline = false;
        void AddText(string value)
        {
            var run = new Run(value);
            if (underline) run.TextDecorations = TextDecorations.Underline;
            target.Add(run);
        }
        void AddLiteral(string value)
        {
            int start = 0;
            foreach (Match match in Emoji.Wpf.EmojiData.MatchOne.Matches(value))
            {
                if (match.Index > start) AddText(value[start..match.Index]);
                target.Add(new Emoji.Wpf.EmojiInline { Text = match.Value, Foreground = Brushes.Black });
                start = match.Index + match.Length;
            }
            if (start < value.Length) AddText(value[start..]);
        }
        foreach (var item in container)
        {
            switch (item)
            {
                case LiteralInline literal:
                    var text = literal.Content.ToString();
                    int cursor = 0;
                    if (editor.LayoutModel.Formulas.Count != 0 &&
                        editor.LayoutModel.MathByLine.TryGetValue(editor.Document.GetLineByOffset(item.Span.Start).LineNumber, out var math))
                        foreach (var formula in math)
                        {
                            if (formula.Start < item.Span.Start || formula.End > item.Span.End + 1) continue;
                            int index = text.IndexOf(formula.Raw, cursor, StringComparison.Ordinal);
                            if (index < 0) continue;
                            AddLiteral(text[cursor..index]);
                            target.Add(NoteTableCell.MathInline(editor, formula));
                            cursor = index + formula.Raw.Length;
                        }
                    AddLiteral(text[cursor..]);
                    break;
                case HtmlInline tag when tag.Tag is "<u>" or "</u>":
                    underline = tag.Tag == "<u>";
                    break;
                case CodeInline code:
                    target.Add(new Run(code.Content) { Tag = code, Background = (Brush)Application.Current.FindResource("NoteInlineBrush") });
                    break;
                case HtmlInline html when html.Tag.TrimEnd('>').TrimEnd('/', ' ').Equals("<br", StringComparison.OrdinalIgnoreCase):
                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;
                case LinkInline { IsImage: false } internalLink when NoteTarget.TryParse(internalLink.Url, out var reference):
                    var source = editor.Document.GetText(item.Span.Start, item.Span.Length);
                    var entry = new NoteTableCell.Reference(reference, internalLink.Url!, NoteLink.Label(internalLink), source);
                    target.Add(entry.Create(editor));
                    break;
                case LinkInline { IsImage: false, FirstChild: not null, Url: { Length: > 0 } url } external:
                    var markdown = editor.Document.GetText(item.Span.Start, item.Span.Length);
                    var shortcut = new NoteTableCell.Link(url, NoteLink.Label(external), markdown);
                    target.Add(shortcut.Create(editor));
                    break;
                case ContainerInline children:
                    Span span = children switch
                    {
                        EmphasisInline { DelimiterChar: '=', DelimiterCount: 2 } =>
                            new Span { Background = (Brush)editor.FindResource("TintBrush"), Tag = "==" },
                        EmphasisInline { DelimiterChar: '~', DelimiterCount: 1 } =>
                            new Span { BaselineAlignment = BaselineAlignment.Subscript, Tag = "~" },
                        EmphasisInline { DelimiterChar: '^' } =>
                            new Span { BaselineAlignment = BaselineAlignment.Superscript, Tag = "^" },
                        EmphasisInline { DelimiterChar: '~' } => new Span { TextDecorations = TextDecorations.Strikethrough, Tag = "~~" },
                        EmphasisInline { DelimiterCount: 2 } => new Bold(),
                        EmphasisInline => new Italic(),
                        LinkInline link when link.FirstChild != null && link.LastChild != null => new Span
                        {
                            ToolTip = link.Url,
                            Tag = NoteLink.From(link, editor.Document)
                        },
                        _ => new Span()
                    };
                    if (span.Tag is NoteLink) span.SetResourceReference(TextElement.ForegroundProperty, "NoteLinkBrush");
                    Append(span.Inlines, children, editor);
                    target.Add(span);
                    break;
                case HtmlEntityInline entity:
                    target.Add(new Run(entity.Transcoded.ToString()));
                    break;
                default:
                    target.Add(new Run(editor.Document.GetText(item.Span.Start, item.Span.Length)));
                    break;
            }
        }
    }
}
