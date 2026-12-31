using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using WpfMath.Parsers;
using WpfMath.Rendering;
using XamlMath;

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor
{
    private readonly List<CollapsedLineSection> mathLines = [];
    private readonly Dictionary<(string Source, bool Display, double Size, Color Color), DrawingImage?> mathImages = [];
    private Popup? mathPopup;

    private void SyncMathLines()
    {
        // AvalonEdit requires one collapsed section behind each visual element
        // that spans physical rows. Keep the original lines and undo history.
        int used = 0;
        if (!SourceMode)
        {
            foreach (var formula in Markup.Formulas)
            {
                if (!formula.Multiline) continue;
                var first = Document.GetLineByOffset(formula.Start).NextLine;
                var last = Document.GetLineByOffset(formula.End - 1);
                if (used < mathLines.Count && mathLines[used] is { IsCollapsed: true } group &&
                    group.Start == first && group.End == last)
                {
                    used++;
                    continue;
                }
                mathLines.Insert(used++, TextArea.TextView.CollapseLines(first, last));
            }
        }
        for (int i = mathLines.Count - 1; i >= used; i--)
        {
            mathLines[i].Uncollapse();
            mathLines.RemoveAt(i);
        }
    }

    private DrawingImage? Typeset(string body, bool display, double size)
    {
        if (body.Length is 0 or > 4096) return null;
        // Bound parser recursion on incomplete or deeply nested pasted input.
        int depth = 0, commands = 0;
        foreach (char c in body)
        {
            if (c == '{' && ++depth > 48) return null;
            if (c == '}' && --depth < 0) return null;
            if (c == '\\' && ++commands > 192) return null;
        }
        if (depth != 0) return null;
        var ink = (SolidColorBrush)FindResource("NoteTextBrush");
        var key = (body, display, size, ink.Color);
        if (mathImages.TryGetValue(key, out var hit)) return hit;
        DrawingImage? image = null;
        try
        {
            var parsed = WpfTeXFormulaParser.Instance.Parse(body.ReplaceLineEndings(" "));
            var env = WpfTeXEnvironment.Create(display ? TexStyle.Display : TexStyle.Text,
                size, "Microsoft YaHei", new SolidColorBrush(ink.Color));
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open()) parsed.RenderTo(dc, env, size);
            if (drawing.Bounds is { Width: > 0 and < 40000, Height: > 0 and < 8000 })
            {
                image = new DrawingImage(drawing);
                image.Freeze();
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Unsupported LaTeX and font failures retain a selectable source.
            image = null;
        }
        if (mathImages.Count >= 96) mathImages.Remove(mathImages.Keys.First());
        mathImages[key] = image;
        return image;
    }

    internal FrameworkElement FormulaView(NoteFormula formula, Action? editCell = null)
    {
        var image = Typeset(formula.Body, formula.Display, FontSize * (formula.Display ? 1.24 : 1.08));
        var box = new Border
        {
            Padding = formula.Display ? new Thickness(4, 8, 4, 8) : new Thickness(2, 1, 2, 1),
            Background = Brushes.Transparent,
            ToolTip = image == null ? "暂不支持此写法，点击编辑 LaTeX" : formula.Body + "\n点击编辑公式",
            MinHeight = TextArea.TextView.DefaultLineHeight,
            Child = image == null ? new TextBlock { Text = formula.Raw, Foreground = (Brush)FindResource("OverdueBrush"),
                TextWrapping = TextWrapping.Wrap, FontSize = FontSize } :
                new Image { Source = image, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        if (!formula.Display && image != null)
        {
            double height = Math.Max(box.MinHeight, image.Height + 2);
            TextBlock.SetBaselineOffset(box, height / 2 + FontSize * 0.31);
        }
        box.AutomationName("公式 " + formula.Body);
        box.SetBinding(formula.Display && editCell == null ? WidthProperty : MaxWidthProperty,
            new Binding(nameof(ActualWidth)) { Source = TextArea.TextView });
        void Edit()
        {
            if (IsReadOnly || SourceMode || !box.IsLoaded) return;
            if (editCell != null) editCell();
            else if (Markup.Formulas.Contains(formula))
                OpenFormula(formula.Display, new(formula.Start, formula.End), formula);
        }
        if (editCell == null) OnClick(box, Edit);
        else
        {
            box.Cursor = Cursors.Hand;
            box.MouseLeftButtonUp += (_, args) => { args.Handled = true; Edit(); };
        }
        box.ContextMenu = new ContextMenu { Style = (Style)FindResource("SoftMenu") };
        box.ContextMenuOpening += (_, args) =>
        {
            args.Handled = true;
            var menu = box.ContextMenu;
            menu.Items.Clear();
            if (!IsReadOnly) menu.Items.Add(TextNoteView.BlockItem("编辑公式", Edit));
            menu.Items.Add(TextNoteView.BlockItem("复制 LaTeX 源码", () =>
            {
                try { Clipboard.SetText(formula.Raw); }
                catch (ExternalException) { report("剪贴板正忙"); }
            }));
            menu.PlacementTarget = box;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
        };
        return box;
    }

    internal void CloseFormula() { if (mathPopup != null) mathPopup.IsOpen = false; }

    internal bool EnterAdjacentMath(bool previous)
    {
        if (SourceMode || IsReadOnly || SelectionLength != 0) return false;
        var target = Markup.Formulas.FirstOrDefault(f => previous ? f.End == CaretOffset : f.Start == CaretOffset);
        if (target == null) return false;
        OpenFormula(target.Display, new(target.Start, target.End), target, previous ? target.Start : target.End);
        return true;
    }

    internal void InsertFormula(bool display, NoteMarkup.EditRange? selection = null)
    {
        if (IsReadOnly || SourceMode) return;
        if (Keyboard.FocusedElement is NoteTableCell cell && IsKeyboardFocusWithin)
        {
            cell.EditMath();
            return;
        }
        var range = selection ?? SelectedRange();
        var existing = Markup.Formulas.FirstOrDefault(f => f.Start <= range.Start && range.End <= f.End &&
            (range.Start != range.End || range.Start < f.End));
        if (existing != null)
        {
            OpenFormula(existing.Display, new(existing.Start, existing.End), existing);
            return;
        }
        if (Markup.Formulas.Any(f => f.Start < range.End && range.Start < f.End)) return;
        for (var line = Document.GetLineByOffset(range.Start); line != null; line = line.NextLine)
        {
            if (!CanFormat(line) || Markup.Tables.ContainsKey(line.LineNumber)) return;
            if (line.EndOffset >= range.End) break;
        }
        var value = Document.GetText(range.Start, range.End - range.Start);
        if (value.Contains('\uE000') || Markup.Links.Any(l => l.Span.Start < range.End && l.Span.End >= range.Start)) return;
        if (selection != null || value.Trim().Length == 0)
            OpenFormula(display, range, null);
        else
            CommitFormula(display || value.AsSpan().ContainsAny('\n', '\r'), range, value.Trim(), null);
    }

    private void OpenFormula(bool display, NoteMarkup.EditRange range, NoteFormula? original, int? exitAt = null)
    {
        var version = Document.Version;
        ShowFormulaEditor(display, original?.Body ?? "", TextArea.TextView, value =>
        {
            if (Document.Version != version || IsReadOnly || SourceMode) return;
            if (original?.Body != value) CommitFormula(display, range, value, original);
            else Leave();
        }, Leave);
        void Leave()
        {
            if (Document.Version != version || exitAt is not int offset) return;
            Select(offset, 0);
            TextArea.Caret.BringCaretToView();
        }
    }

    private void CommitFormula(bool display, NoteMarkup.EditRange range, string value, NoteFormula? original)
    {
        if (value.Length == 0 || IsReadOnly) return;
        if (!display) value = value.ReplaceLineEndings(" ");
        var start = Document.GetLineByOffset(range.Start);
        var end = Document.GetLineByOffset(range.End);
        var nl = TextUtilities.GetNewLineFromDocument(Document, start.LineNumber);
        string open = original?.Open ?? (display ? "$$" : "$");
        string close = original?.Close ?? open;
        bool separate = display && (original == null || original.Multiline || value.AsSpan().ContainsAny('\r', '\n'));
        string gap = separate ? nl : "";
        string raw = open + gap + value.ReplaceLineEndings(nl) + gap + close;
        if (display && original == null)
        {
            if (range.Start != start.Offset) raw = nl + raw;
            if (range.End != end.EndOffset) raw += nl;
        }
        ReplaceRange(range, raw);
    }

    internal void ShowFormulaEditor(bool display, string initial, FrameworkElement anchor, Action<string> apply, Action? cancel = null)
    {
        CloseFormula();
        var popup = mathPopup = new Popup { AllowsTransparency = true, StaysOpen = false,
            PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        if (anchor == TextArea.TextView)
        {
            var caret = TextArea.Caret.CalculateCaretRectangle();
            popup.Placement = PlacementMode.RelativePoint;
            popup.VerticalOffset = caret.Bottom - TextArea.TextView.ScrollOffset.Y + 3;
            popup.HorizontalOffset = Math.Max(0, Math.Min(caret.Left, ActualWidth - 354));
        }
        var input = Ui.Input("LaTeX 公式", initial);
        input.FontFamily = new FontFamily("Consolas");
        input.FontSize = 14;
        input.AcceptsReturn = display;
        input.TextWrapping = TextWrapping.Wrap;
        input.MinLines = display ? 3 : 1;
        input.MaxLines = 7;
        input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        TextNoteView.SetupEditMenu(input);
        var preview = new Border { MinHeight = 40, MaxHeight = 152, Padding = new Thickness(5),
            Margin = new Thickness(0, 7, 0, 8), CornerRadius = new CornerRadius(5) };
        preview.SetResourceReference(Border.BackgroundProperty, "NoteInlineBrush");
        void Refresh()
        {
            var text = input.Text.Trim();
            preview.Child = Typeset(text, display, 19) is { } image
                ? new Image { Source = image, StretchDirection = StretchDirection.DownOnly }
                : Ui.Text(text.Length == 0 ? @"例如 \frac{a}{b} 或 x^2" : "暂时无法排版，仍可保留源码", 12, "MutedBrush");
        }
        void Done(bool commit)
        {
            var text = input.Text.Trim();
            if (commit && text.Length == 0) return;
            popup.IsOpen = false;
            if (anchor == TextArea.TextView) TextArea.Focus();
            else anchor.Focus();
            if (commit) apply(text);
            else cancel?.Invoke();
        }
        input.TextChanged += (_, _) => Refresh();
        input.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) Done(false);
            else if (args.Key == Key.Enter && (!display || Keyboard.Modifiers == ModifierKeys.Control))
                Done(true);
            else return;
            args.Handled = true;
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Ui.Button("取消", () => Done(false)));
        var save = Ui.Button("保存", () => Done(true));
        save.Margin = new Thickness(6, 0, 0, 0);
        save.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
        save.SetResourceReference(Control.ForegroundProperty, "AccentInkBrush");
        buttons.Children.Add(save);
        var title = Ui.Heading(display ? "公式块   Ctrl+Enter 保存" : "行内公式   Enter 保存", 14);
        title.Margin = new Thickness(0, 0, 0, 8);
        var panel = new StackPanel { Children = { title, input, preview, buttons } };
        var card = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
            Child = panel, Padding = new Thickness(12), Width = Math.Clamp(ActualWidth, 280, 398) };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
        popup.Child = card;
        popup.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        popup.Closed += (_, _) => { if (mathPopup == popup) mathPopup = null; };
        Refresh();
        popup.IsOpen = true;
    }
}
