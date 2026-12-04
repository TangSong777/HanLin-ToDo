using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace HanLin.ToDo;

internal sealed class TaskInfoEditor : StackPanel
{
    private readonly StackPanel rows = new();
    private readonly Grid labels = MakeColumns();
    private readonly Button add;
    private readonly List<(Grid Row, TextBox Name, TextBox Value)> fields = [];

    public TaskInfoEditor(IEnumerable<TodoInfo> entries)
    {
        Margin = new Thickness(0, 14, 0, 0);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        add = Ui.Button("添加信息", () => Add(new("", ""), focus: true));
        DockPanel.SetDock(add, Dock.Right);
        header.Children.Add(add);
        var title = Ui.Heading("补充信息", 14);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        Children.Add(header);

        AddColumn(labels, Ui.Text("名称", 12, "MutedBrush"), 0);
        AddColumn(labels, Ui.Text("内容", 12, "MutedBrush"), 1);
        labels.Margin = new Thickness(0, 0, 0, 3);
        Children.Add(labels);
        Children.Add(rows);
        foreach (var entry in entries)
        {
            if (entry is not null)
                Add(entry);
        }
        UpdateLabels();
    }

    private static Grid MakeColumns()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(108) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(34) });
        return grid;
    }

    private static void AddColumn(Grid row, FrameworkElement field, int column)
    {
        Grid.SetColumn(field, column);
        row.Children.Add(field);
    }

    private void Add(TodoInfo entry, bool focus = false)
    {
        var row = MakeColumns();
        row.Margin = new Thickness(0, 0, 0, 5);
        var name = Ui.Input("补充信息名称", entry.Name ?? "");
        name.MaxLength = 100;
        name.Margin = new Thickness(0, 0, 6, 0);
        name.MinHeight = 32;
        name.Padding = new Thickness(7, 6, 7, 6);
        name.VerticalAlignment = VerticalAlignment.Top;
        var value = Ui.Input("补充信息内容", entry.Value ?? "");
        value.MaxLength = 4000;
        value.AcceptsReturn = true;
        value.TextWrapping = TextWrapping.Wrap;
        value.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        value.MinHeight = 32;
        value.Padding = name.Padding;
        value.VerticalContentAlignment = VerticalAlignment.Center;
        value.MaxHeight = 100;
        var remove = Ui.Button("移除这条补充信息", () =>
        {
            int index = fields.FindIndex(field => field.Row == row);
            fields.RemoveAt(index);
            rows.Children.Remove(row);
            UpdateLabels();
            if (fields.Count == 0)
                add.Focus();
            else
                fields[System.Math.Min(index, fields.Count - 1)].Name.Focus();
        }, "close");
        remove.HorizontalAlignment = HorizontalAlignment.Right;
        remove.VerticalAlignment = VerticalAlignment.Top;
        AddColumn(row, name, 0);
        AddColumn(row, value, 1);
        AddColumn(row, remove, 2);
        fields.Add((row, name, value));
        rows.Children.Add(row);
        UpdateLabels();
        if (focus)
            FocusField(name);
    }

    private void UpdateLabels() => labels.Visibility = fields.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

    private static void FocusField(TextBox input)
    {
        input.Focus();
        input.BringIntoView();
    }

    public bool TryRead(out TodoInfo[]? entries)
    {
        var values = new List<TodoInfo>();
        entries = null;
        foreach (var (_, nameBox, valueBox) in fields)
        {
            string name = nameBox.Text.Trim();
            string value = valueBox.Text.Trim();
            if (name.Length == 0 && value.Length == 0)
                continue;
            if (name.Length == 0 || value.Length == 0)
            {
                FocusField(name.Length == 0 ? nameBox : valueBox);
                return false;
            }
            values.Add(new(name, value));
        }
        entries = values.Count == 0 ? null : values.ToArray();
        return true;
    }
}
