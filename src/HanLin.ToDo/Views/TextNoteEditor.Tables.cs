using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;

namespace HanLin.ToDo;

internal sealed partial class TextNoteEditor
{
    // Reuse the inline visual during AvalonEdit reflow. Replacing a focused
    // RichTextBox would discard its selection, mouse capture and IME composition.
    private Grid? activeRow;
    // A width change makes AvalonEdit regenerate otherwise untouched visual lines.
    // Reuse just those visible grids for this layout pass.
    internal Dictionary<DocumentLine, Grid> ResizingRows { get; } = new();
    internal event Action? InsertCellReference;
    private bool writingCell;

    internal Grid? EditingRow(DocumentLine line, NoteMarkup.Row data) =>
        data.Data != null && activeRow?.Children.Count == data.Columns &&
        activeRow.Children[0] is Border { Child: NoteTableCell cell } && cell.Line == line ? activeRow : null;

    internal void RefreshReferences()
    {
        ResizingRows.Clear();
        if (activeRow != null)
            foreach (var border in activeRow.Children.OfType<Border>())
                if (border.Child is NoteTableCell cell) cell.RefreshReferences();
        NoteTableView.InvalidateReferences(this);
        TextArea.TextView.Redraw();
    }

    internal void Activate(NoteTableCell cell)
    {
        TextArea.Caret.Hide();
        activeRow = (Grid)((Border)cell.Parent).Parent;
        if (SelectionLength != 0) TextArea.ClearSelection();
    }

    private NoteTable? TableFor(NoteTableCell cell) =>
        !SourceMode && !cell.Line.IsDeleted && Markup.Tables.TryGetValue(cell.Line.LineNumber, out var row) &&
        row.Data != null && cell.Column < row.Columns ? new NoteTable(Document, row) : null;

    internal void WriteCell(NoteTableCell cell, bool merge)
    {
        if (IsReadOnly || writingCell || TableFor(cell) is not { } table) return;
        string updated = table.WithCell(cell.Line, cell.Column, cell.Markdown());
        if (Document.GetText(cell.Line) == updated) return;
        var stack = Document.UndoStack;
        var key = (cell.Line.LineNumber, cell.Column);
        if (merge && key.Equals(stack.LastGroupDescriptor)) stack.StartContinuedUndoGroup(key);
        else stack.StartUndoGroup(key);
        writingCell = true;
        try
        {
            Document.Replace(cell.Line.Offset, cell.Line.Length, updated);
        }
        finally
        {
            writingCell = false;
            stack.EndUndoGroup();
        }
    }

    internal bool PasteCells(NoteTableCell cell, string text)
    {
        if (IsReadOnly || TableFor(cell) is not { } table) return false;
        var rows = text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Select(line => line.Split('\t')).ToArray();
        int number = cell.Line.LineNumber;
        int column = cell.Column;
        table.Paste(table.IndexOf(number), column, rows);
        FocusCell(number, column, end: true);
        return true;
    }

    internal void UndoCell(NoteTableCell cell, bool redo)
    {
        if (IsReadOnly || cell.Line.IsDeleted) return;
        int number = cell.Line.LineNumber;
        if (redo) Redo();
        else Undo();
        FocusCell(number, cell.Column, end: true);
    }

    internal void EnterTable(int offset)
    {
        int line = Document.GetLineByOffset(offset).LineNumber;
        if (Markup.Tables.ContainsKey(line)) FocusCell(line, 0);
    }

    internal bool BackIntoTable()
    {
        if (SourceMode || IsReadOnly || SelectionLength != 0) return false;
        var line = Document.GetLineByOffset(CaretOffset);
        // Escape also leaves the outer caret just past the last inline row.
        if (CaretOffset == line.Offset) line = line.PreviousLine;
        else if (CaretOffset != line.EndOffset) return false;
        if (line == null || !Markup.Tables.TryGetValue(line.LineNumber, out var data)) return false;
        var table = new NoteTable(Document, data);
        if (line.LineNumber != table.First + table.Rows) return false;
        FocusCell(table.LineAt(table.Rows - 1), table.Columns - 1, end: true);
        return true;
    }

    internal void ResizeTable(NoteTable table, bool rows, int delta, int anchorRow)
    {
        if (SourceMode || IsReadOnly || delta == 0) return;
        if (delta < 0 && -delta > table.EmptyTail(rows)) return;
        int count = rows ? table.Rows : table.Columns;
        int index = count + Math.Min(0, delta);
        if (index < 1) return;
        int focus = delta > 0 ? count : index - 1;
        int line = table.LineAt(rows ? focus : anchorRow);
        if (rows) table.ChangeRow(index, delta > 0, Math.Abs(delta));
        else table.ChangeColumn(index, delta > 0, Math.Abs(delta));
        FocusCell(line, rows ? 0 : focus);
    }

    private void FocusCell(int line, int column, bool end = false)
    {
        if (line < 1 || line > Document.LineCount) return;
        if (Markup.Tables.TryGetValue(line, out var row)) column = Math.Clamp(column, 0, row.Columns - 1);
        var view = TextArea.TextView;
        view.EnsureVisualLines();
        // ScrollViewer.ScrollToVerticalOffset queues a layout command. Move the
        // virtualized view itself so the destination cell exists before Focus().
        var target = view.GetOrConstructVisualLine(Document.GetLineByNumber(line));
        double top = view.GetVisualTopByDocumentLine(line);
        var scroll = (IScrollInfo)view;
        double height = Math.Min(target.Height, scroll.ViewportHeight);
        double offset = Math.Clamp(scroll.VerticalOffset, top - (scroll.ViewportHeight - height), top);
        if (Math.Abs(scroll.VerticalOffset - offset) > 0.01)
        {
            scroll.SetVerticalOffset(offset);
            view.EnsureVisualLines();
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(view); i++)
        {
            if (VisualTreeHelper.GetChild(view, i) is not Grid grid || grid.Children.Count <= column ||
                grid.Children[column] is not Border { Child: NoteTableCell next } ||
                next.Line.IsDeleted || next.Line.LineNumber != line) continue;
            next.Focus();
            next.CaretPosition = end ? next.Document.ContentEnd : next.Document.ContentStart;
            return;
        }
        TextArea.Focus();
        Select(Document.GetLineByNumber(line).Offset, 0);
    }

    internal bool HandleCellKey(KeyEventArgs args)
    {
        if (NoteTableCell.From(args.OriginalSource) is not { } cell) return false;
        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.Control && args.Key == Key.E)
        {
            Select(cell.Line.Offset, 0);
            return false;
        }
        if (TableFor(cell) is not { } table) return true;
        int row = table.IndexOf(cell.Line.LineNumber), column = cell.Column;
        if (mods == ModifierKeys.None && args.Key == Key.Escape)
        {
            args.Handled = true;
            TextArea.Focus();
            Select(Document.GetLineByNumber(table.First + table.Rows).EndOffset, 0);
            return true;
        }
        if (mods != ModifierKeys.None && mods != ModifierKeys.Shift) return true;
        // RichTextBox owns Enter (new paragraph) and Shift+Enter (soft break).
        // Only move when the caret has actually reached a cell boundary.
        bool previous = mods == ModifierKeys.Shift;
        if (args.Key == Key.Tab)
        {
            column += previous ? -1 : 1;
            if (column == table.Columns) { row++; column = 0; }
            else if (column < 0) { row--; column = table.Columns - 1; }
        }
        else if (!previous && cell.Selection.IsEmpty && args.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            previous = args.Key is Key.Up or Key.Left;
            int direction = previous ? -1 : 1;
            if (args.Key is Key.Up or Key.Down)
            {
                if (cell.CaretPosition.GetLineStartPosition(direction) != null) return true;
                row += direction;
            }
            else
            {
                var logical = previous ? LogicalDirection.Backward : LogicalDirection.Forward;
                if (cell.CaretPosition.GetNextInsertionPosition(logical) != null) return true;
                column += direction;
            }
            if (row < 0 || row >= table.Rows || column < 0 || column >= table.Columns)
            {
                args.Handled = true;
                int number = previous ? table.First - 1 : table.First + table.Rows + 1;
                if (number < 1 || number > Document.LineCount) return true;
                var line = Document.GetLineByNumber(number);
                TextArea.Focus();
                Select(previous ? line.EndOffset : line.Offset, 0);
                TextArea.Caret.BringCaretToView();
                return true;
            }
        }
        else return true;
        args.Handled = true;
        if (row < 0) return true;
        if (row == table.Rows)
        {
            if (IsReadOnly) return true;
            table.ChangeRow(row, true);
        }
        FocusCell(table.LineAt(row), column, previous);
        return true;
    }

    internal void AddCellLinkEdit(NoteTableCell cell, System.Windows.Documents.Inline target, ContextMenu menu, ContextMenuEventArgs? args = null)
    {
        if (cell.Line.IsDeleted || !Markup.Tables.TryGetValue(cell.Line.LineNumber, out var row) ||
            row.Data == null || cell.Column >= row.Data.Count) return;

        // The active cell can outlive several parses. Match the clicked span in the
        // current source, and edit it there so WPF cannot flatten its link on reflow.
        int index = 0;
        for (var p = cell.Document.ContentStart; p != null && p.CompareTo(target.ElementStart) < 0;
             p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart &&
                p.GetAdjacentElement(LogicalDirection.Forward) is System.Windows.Documents.Inline { Tag: NoteLink or NoteTableCell.Reference or NoteTableCell.Link }) index++;
        }
        var link = row.Data[cell.Column].Descendants<LinkInline>()
            .Where(item => item.FirstChild != null && item.LastChild != null).ElementAtOrDefault(index);
        if (link == null || link.IsImage) return;
        var url = target.Tag switch
        {
            NoteTableCell.Reference referenceLink => referenceLink.Url,
            NoteTableCell.Link external => external.Url,
            _ => target.ToolTip as string
        };
        if (link.Url != url && (NoteMarkdown.LocalPath(url) is not { } pathToMatch ||
            NoteMarkdown.LocalPath(link.Url) != pathToMatch)) return;
        if (args != null && NoteMarkdown.LocalPath(link.Url) is { } path)
        {
            FileMenuRequested?.Invoke(new TextNotePart(NoteLink.Label(link), path), LinkEdit(link), args);
            return;
        }
        if (NoteTarget.TryParse(link.Url, out var reference))
        {
            var open = TextNoteView.BlockItem("打开原文", () => Follow(reference));
            var original = Document.GetText(link.Span.Start, link.Span.Length);
            var copy = TextNoteView.BlockItem("复制引用", () => CopyLink(original));
            var version = Document.Version;
            var restore = TextNoteView.BlockItem("恢复动态显示", () =>
            {
                if (Document.Version == version)
                    ReplaceLink(link.Span.Start, original, reference.Markdown(Workspace.Resolve(reference)?.Label ?? NoteLink.Label(link)));
            });
            if (!IsReadOnly && link.Url!.EndsWith("?fixed", StringComparison.Ordinal)) menu.Items.Insert(0, restore);
            menu.Items.Insert(0, copy);
            menu.Items.Insert(0, open);
            menu.Closed += Clear;
            void Clear(object sender, RoutedEventArgs args)
            {
                menu.Closed -= Clear;
                menu.Items.Remove(open);
                menu.Items.Remove(copy);
                menu.Items.Remove(restore);
            }
        }
        if (IsReadOnly) return;
        var edit = LinkEdit(link);
        TextNoteView.AddLinkEditItem(menu, Workspace.ReferenceLabel(link.Url, NoteLink.Label(link)), value =>
        {
            edit(value);
            if (!cell.Line.IsDeleted) FocusCell(cell.Line.LineNumber, cell.Column, end: true);
        });
    }

    internal void AddTableActions(NoteTableCell cell, ContextMenu menu)
    {
        if (TableFor(cell) is not { } table) return;
        int row = table.IndexOf(cell.Line.LineNumber), column = cell.Column;
        menu.Items.Add(TextNoteView.BlockItem("插入引用", () =>
        {
            cell.Focus();
            InsertCellReference?.Invoke();
        }));
        void Add(string label, bool horizontal, int index, bool insert = true)
        {
            var item = new MenuItem { Header = Ui.Text(label), Style = (Style)FindResource("SoftMenuItem") };
            item.Click += (_, _) =>
            {
                if (IsReadOnly || TableFor(cell) is not { } current) return;
                int position = insert ? index : Math.Min(index, (horizontal ? current.Rows : current.Columns) - 2);
                if (horizontal) current.ChangeRow(index, insert);
                else current.ChangeColumn(index, insert);
                FocusCell(current.LineAt(horizontal ? position : row), horizontal ? column : position);
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator { Style = (Style)FindResource("SoftMenuDivider") });
        if (row > 0) Add("在上方插入行", true, row);
        Add("在下方插入行", true, row + 1);
        Add("在左侧插入列", false, column);
        Add("在右侧插入列", false, column + 1);
        if (row > 0) Add("删除当前行", true, row, false);
        if (table.Columns > 1) Add("删除当前列", false, column, false);
    }
}
