using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;

namespace HanLin.ToDo;

// AvalonEdit virtualizes each table row separately. Keep one pair of handles on
// the note, outside the cell controls, so dragging never changes text selection.
internal sealed class TableHandles : Canvas
{
    internal const double Thickness = 16;
    private readonly TextNoteEditor editor;
    private readonly Border bottom;
    private readonly Border right;
    private readonly TextBlock count = Ui.Text("", 12, "NoteTextBrush");
    private readonly Border badge;
    private readonly Border removal = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private NoteTable? table;
    private ColumnDefinitionCollection? columns;
    private Rect area;
    private int anchorRow;
    private Border? pressed;
    private Point start;
    private bool dragged;
    private int delta;
    private int removable;

    internal TableHandles(TextNoteEditor editor, Grid body)
    {
        this.editor = editor;
        ClipToBounds = true;
        Visibility = Visibility.Collapsed;
        removal.SetResourceReference(Border.BackgroundProperty, "NoteSelectionBrush");
        removal.Opacity = 0.6;
        Children.Add(removal);
        bottom = Handle("点击在下方插入一行\n拖拽插入或删除多行", Cursors.SizeNS);
        right = Handle("点击在右侧插入一列\n拖拽插入或删除多列", Cursors.SizeWE);
        badge = new Border
        {
            Child = count, Padding = new Thickness(7, 3, 7, 3), CornerRadius = new CornerRadius(4),
            Visibility = Visibility.Collapsed, IsHitTestVisible = false
        };
        badge.SetResourceReference(Border.BackgroundProperty, "PressBrush");
        Children.Add(badge);
        body.PreviewMouseMove += (_, e) =>
        {
            if (pressed != null) Preview(e.GetPosition(this));
            else if (e.LeftButton == MouseButtonState.Released) Track(e.GetPosition(body));
            else Hide();
        };
        body.MouseLeave += (_, _) => { if (pressed == null) Hide(); };
        body.PreviewKeyDown += (_, e) =>
        {
            if (pressed == null || e.Key != Key.Escape) return;
            e.Handled = true;
            Hide();
        };
        editor.Document.Changing += (_, _) => Hide();
        editor.TextArea.TextView.ScrollOffsetChanged += (_, _) => Hide();
        editor.TextArea.TextView.SizeChanged += (_, _) => Hide();
        editor.TextArea.TextView.VisualLinesChanged += (_, _) => Hide();
    }

    private Border Handle(string tip, Cursor cursor)
    {
        var plus = Ui.Text("+", 16, "MutedBrush");
        plus.HorizontalAlignment = HorizontalAlignment.Center;
        plus.VerticalAlignment = VerticalAlignment.Center;
        var bar = new Border
        {
            Cursor = cursor, ToolTip = tip, Child = plus, CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1), SnapsToDevicePixels = true
        };
        bar.AutomationName(tip);
        bar.SetResourceReference(Border.BorderBrushProperty, "EdgeBrush");
        bar.SetResourceReference(Border.BackgroundProperty, "TintBrush");
        bar.MouseEnter += (_, _) => bar.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
        bar.MouseLeave += (_, _) => bar.SetResourceReference(Border.BackgroundProperty, "TintBrush");
        bar.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (table == null) return;
            pressed = bar;
            removable = table.EmptyTail(bar == bottom);
            start = e.GetPosition(this);
            dragged = false;
            delta = 1;
            ToolTipService.SetIsEnabled(bar, false);
            // CaptureMouse can synchronously dispatch a move with the button down.
            if (!bar.CaptureMouse()) Hide();
        };
        bar.LostMouseCapture += (_, _) => Hide();
        bar.MouseLeftButtonUp += (_, e) =>
        {
            if (pressed != bar || table == null) return;
            e.Handled = true;
            Preview(e.GetPosition(this));
            var target = table;
            int change = delta;
            Hide();
            editor.ResizeTable(target, bar == bottom, change, anchorRow);
        };
        Children.Add(bar);
        return bar;
    }

    private void Hide()
    {
        var bar = pressed;
        pressed = null;
        table = null;
        columns = null;
        if (bar != null)
        {
            if (bar.IsMouseCaptured) bar.ReleaseMouseCapture();
            ToolTipService.SetIsEnabled(bar, true);
        }
        badge.Visibility = Visibility.Collapsed;
        removal.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Collapsed;
    }

    private void Track(Point point)
    {
        var view = editor.TextArea.TextView;
        if (editor.IsReadOnly || editor.SourceMode || !view.VisualLinesValid || !view.IsArrangeValid)
        {
            Hide();
            return;
        }
        var origin = view.TranslatePoint(new Point(), (Grid)Parent);
        var viewport = new Rect(origin, view.RenderSize);
        var local = point - origin;
        var hovered = view.GetDocumentLineByVisualTop(Math.Max(0, local.Y + view.ScrollOffset.Y));
        if (!viewport.Contains(point) || !editor.LayoutModel.Tables.TryGetValue(hovered.LineNumber, out var data))
        {
            Hide();
            return;
        }
        if (table != null && hovered.LineNumber >= table.First && hovered.LineNumber <= table.First + table.Rows &&
            Contains(point, area))
        {
            anchorRow = table.IndexOf(hovered.LineNumber);
            return;
        }
        var current = new NoteTable(editor.Document, data);
        columns = null;
        var bounds = Rect.Empty;
        bool lastVisible = false;
        int first = current.First;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(view); i++)
        {
            if (VisualTreeHelper.GetChild(view, i) is not Grid { Tag: DocumentLine line } row ||
                line.IsDeleted || line.LineNumber < first || line.LineNumber > first + current.Rows) continue;
            bounds.Union(new Rect(row.TranslatePoint(new Point(), (Grid)Parent), row.RenderSize));
            if (row.ColumnDefinitions.Count == current.Columns) columns = row.ColumnDefinitions;
            if (line.LineNumber == first + current.Rows) lastVisible = true;
        }
        bounds.Intersect(viewport);
        if (bounds.IsEmpty || columns == null || !Contains(point, bounds))
        {
            Hide();
            return;
        }
        table = current;
        anchorRow = current.IndexOf(hovered.LineNumber);
        Visibility = Visibility.Visible;
        area = bounds;
        Place(right, new Rect(bounds.Right, bounds.Top, Thickness, bounds.Height));
        if (lastVisible && bounds.Bottom + Thickness <= viewport.Bottom + 1)
            Place(bottom, new Rect(bounds.Left, bounds.Bottom, bounds.Width, Thickness));
        else bottom.Visibility = Visibility.Collapsed;
    }

    private static bool Contains(Point point, Rect bounds) =>
        point.X >= bounds.Left && point.X <= bounds.Right + Thickness &&
        point.Y >= bounds.Top && point.Y <= bounds.Bottom + Thickness;

    private static void Place(Border bar, Rect rect)
    {
        SetLeft(bar, rect.Left);
        SetTop(bar, rect.Top);
        bar.Width = rect.Width;
        bar.Height = rect.Height;
        bar.Visibility = Visibility.Visible;
    }

    private void Preview(Point point)
    {
        if (table == null) return;
        bool rows = pressed == bottom;
        var movement = point - start;
        if (!dragged && Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        dragged = true;
        double distance = rows ? movement.Y : movement.X;
        double step = rows ? editor.Typography.Secondary * editor.FontFamily.LineSpacing + 7 : 60;
        removal.Visibility = Visibility.Collapsed;
        delta = distance < 0 ? -PreviewRemoval(table, rows, point)
            : (int)Math.Round(distance / step, MidpointRounding.AwayFromZero);
        count.Text = (delta > 0 ? "+" : "") + delta + (rows ? " 行" : " 列");
        badge.Visibility = Visibility.Visible;
        badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        SetLeft(badge, Math.Clamp(point.X + 12, 0, Math.Max(0, ActualWidth - badge.DesiredSize.Width)));
        SetTop(badge, Math.Clamp(point.Y - badge.DesiredSize.Height - 8, 0, Math.Max(0, ActualHeight - badge.DesiredSize.Height)));
    }

    // Snap inward to the actual cells, including wrapped rows and unequal columns.
    private int PreviewRemoval(NoteTable current, bool rows, Point point)
    {
        var view = editor.TextArea.TextView;
        double origin = view.TranslatePoint(new Point(), this).Y - view.ScrollOffset.Y;
        double end = rows ? area.Bottom : area.Right;
        int removed = 0;
        for (int i = (rows ? current.Rows : current.Columns) - 1; removed < removable; i--)
        {
            double begin = rows ? origin + view.GetVisualTopByDocumentLine(current.LineAt(i))
                : area.Left + columns![i].Offset;
            if ((rows ? point.Y : point.X) > (begin + end) / 2) break;
            end = begin;
            removed++;
        }
        if (removed == 0) return 0;
        var position = rows ? new Point(area.Left, Math.Clamp(end, area.Top, area.Bottom))
            : new Point(Math.Clamp(end, area.Left, area.Right), area.Top);
        Place(removal, new Rect(position, area.BottomRight));
        return removed;
    }
}
