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

    private void FocusCell(int line, int column, bool end = false, bool select = false, double? goalX = null)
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
            if (select) next.SelectAll();
            else if (goalX is double x && next.GetPositionFromPoint(new Point(x, end ? Math.Max(0, next.ActualHeight - 2) : 2), true) is { } at)
                next.CaretPosition = at;
            else next.CaretPosition = end ? next.Document.ContentEnd : next.Document.ContentStart;
            return;
        }
        TextArea.Focus();
        Select(Document.GetLineByNumber(line).Offset, 0);
    }

    internal bool EditTable(NoteTableCell cell, Key key, ModifierKeys mods)
    {
        if (TableFor(cell) is not { } table) return false;
        if (!IsReadOnly && cell.FormatSelection(key, mods)) return true;
        if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.Z)
        {
            if (!IsReadOnly && CanRedo) UndoCell(cell, true);
            return true;
        }
        int row = table.IndexOf(cell.Line.LineNumber), column = cell.Column;
        if (mods == ModifierKeys.Alt && key is Key.L or Key.C or Key.R)
        {
            if (!IsReadOnly)
            {
                table.Align(column, key switch { Key.L => ":---", Key.R => "---:", _ => ":---:" });
                FocusCell(table.LineAt(row), column, end: true);
            }
            return true;
        }
        if (mods == ModifierKeys.None && cell.Selection.IsEmpty && key is Key.Back or Key.Left or Key.Right)
        {
            bool back = key != Key.Right;
            if (cell.CaretPosition.GetNextInsertionPosition(back ? LogicalDirection.Backward : LogicalDirection.Forward) != null)
                return false;
            // At an outer boundary, never let editing remove a table delimiter.
            int target = row * table.Columns + column + (back ? -1 : 1);
            if (target >= 0 && target < table.Rows * table.Columns)
                FocusCell(table.LineAt(target / table.Columns), target % table.Columns, end: back);
            else if (!back && !IsReadOnly && table.First + table.Rows == Document.LineCount)
                StartNextLine();
            else
            {
                int line = back ? table.First - 1 : table.First + table.Rows + 1;
                if (line >= 1 && line <= Document.LineCount)
                {
                    var neighbor = Document.GetLineByNumber(line);
                    TextArea.Focus();
                    Select(back ? neighbor.EndOffset : neighbor.Offset, 0);
                    TextArea.Caret.BringCaretToView();
                }
            }
            return true;
        }
        const ModifierKeys move = ModifierKeys.Control | ModifierKeys.Alt;
        const ModifierKeys arrows = ModifierKeys.Shift | ModifierKeys.Alt;
        var (dy, dx) = (mods, key) switch
        {
            (move, Key.T) or (arrows, Key.Up) => (-1, 0),
            (move, Key.B) or (arrows, Key.Down) => (1, 0),
            (move, Key.L) or (arrows, Key.Left) => (0, -1),
            (move, Key.R) or (arrows, Key.Right) => (0, 1),
            _ => (0, 0)
        };
        if (dx != 0 || dy != 0)
        {
            if (!IsReadOnly && table.Move(row, column, dy, dx))
                FocusCell(table.LineAt(row + dy), column + dx, true);
            return true;
        }
        if (mods == ModifierKeys.Control && key == Key.A)
        {
            var content = new TextRange(cell.Document.ContentStart, cell.Document.ContentEnd);
            if (!cell.Selection.IsEmpty && cell.Selection.Text == content.Text ||
                content.Text.TrimEnd('\r', '\n').Length == 0 && cell.Document.Blocks.OfType<Paragraph>().All(p => p.Inlines.Count == 0))
            {
                var block = Model.AtLine(cell.Line.LineNumber);
                TextArea.Focus();
                SelectBlocks(block, block);
            }
            else cell.SelectAll();
            return true;
        }
        if (key is not (Key.OemMinus or Key.Subtract) || IsReadOnly) return false;
        if (mods == ModifierKeys.Control)
        {
            if (row > 0)
            {
                int next = Math.Min(row, table.Rows - 2);
                table.ChangeRow(row, false);
                FocusCell(table.LineAt(next), column);
            }
            return true;
        }
        if (mods != (ModifierKeys.Control | ModifierKeys.Shift)) return false;
        if (table.Columns > 1)
        {
            int next = Math.Min(column, table.Columns - 2);
            table.ChangeColumn(column, false);
            FocusCell(table.LineAt(row), next);
        }
        return true;
    }

    internal bool HandleCellKey(KeyEventArgs args)
    {
        if (NoteTableCell.From(args.OriginalSource) is not { } cell) return false;
        var mods = Keyboard.Modifiers;
        if (EditTable(cell, args.Key == Key.System ? args.SystemKey : args.Key, mods))
            return args.Handled = true;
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
        else if (!previous && cell.Selection.IsEmpty && args.Key is Key.Up or Key.Down)
        {
            previous = args.Key == Key.Up;
            int direction = previous ? -1 : 1;
            if (cell.CaretPosition.GetLineStartPosition(direction) != null) return true;
            row += direction;
            if (row < 0 || row >= table.Rows)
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
        double? x = args.Key is Key.Up or Key.Down
            ? cell.CaretPosition.GetCharacterRect(LogicalDirection.Forward).X : null;
        FocusCell(table.LineAt(row), column, previous, select: args.Key == Key.Tab, goalX: x);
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
            var open = Ui.MenuEntry("打开原文", "open", () => Follow(reference));
            var original = Document.GetText(link.Span.Start, link.Span.Length);
            var copy = Ui.MenuEntry("复制引用", "copy", () => CopyLink(original));
            var version = Document.Version;
            var restore = Ui.MenuEntry("恢复动态显示", "refresh", () =>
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
        menu.Items.Add(Ui.MenuEntry("插入行内公式", "math", () => cell.EditMath()));
        menu.Items.Add(Ui.MenuEntry("插入引用", "link", () =>
        {
            cell.Focus();
            InsertCellReference?.Invoke();
        }));
        void Add(string label, string icon, bool horizontal, int index, bool insert = true)
        {
            var item = Ui.MenuEntry(label, icon);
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
        const ModifierKeys move = ModifierKeys.Shift | ModifierKeys.Alt;
        var align = Ui.MenuEntry("列对齐", "align-center");
        foreach (var (title, key, icon) in new[]
        {
            ("靠左", Key.L, "align-left"),
            ("居中", Key.C, "align-center"),
            ("靠右", Key.R, "align-right")
        })
            align.Items.Add(Ui.MenuEntry(title, icon, () => EditTable(cell, key, ModifierKeys.Alt), $"Alt+{key}"));
        menu.Items.Add(align);
        if (row > 0) menu.Items.Add(Ui.MenuEntry("上移行", "up", () => EditTable(cell, Key.Up, move)));
        if (row < table.Rows - 1) menu.Items.Add(Ui.MenuEntry("下移行", "down", () => EditTable(cell, Key.Down, move)));
        if (column > 0) menu.Items.Add(Ui.MenuEntry("左移列", "left", () => EditTable(cell, Key.Left, move)));
        if (column < table.Columns - 1) menu.Items.Add(Ui.MenuEntry("右移列", "right", () => EditTable(cell, Key.Right, move)));
        if (row > 0) Add("在上方插入行", "row-above", true, row);
        Add("在下方插入行", "row-below", true, row + 1);
        Add("在左侧插入列", "column-left", false, column);
        Add("在右侧插入列", "column-right", false, column + 1);
        if (row > 0) Add("删除当前行", "remove-row", true, row, false);
        if (table.Columns > 1) Add("删除当前列", "remove-column", false, column, false);
    }
}
