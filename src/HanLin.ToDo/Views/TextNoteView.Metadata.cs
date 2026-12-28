using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HanLin.ToDo;

internal sealed partial class TextNoteView
{
    private readonly DatePicker datePicker = new()
    {
        Style = (Style)Application.Current.FindResource("QuickDatePicker"),
        Tag = "修改便签日期", FirstDayOfWeek = DayOfWeek.Monday,
        Width = 24, Height = 29, Cursor = Cursors.Hand
    };
    private readonly TextBlock dateText = Label("", 12, "MutedBrush");
    private readonly TextBlock categoryText = Label("", 12, "MutedBrush");
    private DateOnly displayedDate;

    public Func<DateOnly, bool>? ChangeDate { get; set; }
    public event Action? ArchiveRequested;

    private void AddMetadata()
    {
        var bar = new DockPanel { Margin = new Thickness(6, 0, 8, 0) };
        var date = Ui.Button("修改便签日期", () => datePicker.IsDropDownOpen = true);
        date.Content = dateText;
        date.Cursor = Cursors.Hand;
        date.Padding = new Thickness(1, 0, 5, 0);
        datePicker.CalendarClosed += (_, _) =>
        {
            if (datePicker.SelectedDate is DateTime selected && DateOnly.FromDateTime(selected) != displayedDate)
                ChangeDate?.Invoke(DateOnly.FromDateTime(selected));
            datePicker.SelectedDate = displayedDate.ToDateTime(TimeOnly.MinValue);
        };
        bar.Children.Add(datePicker);
        bar.Children.Add(date);
        var archive = Ui.Button("归档便签", () => ArchiveRequested?.Invoke());
        archive.HorizontalAlignment = HorizontalAlignment.Right;
        archive.Cursor = Cursors.Hand;
        archive.Padding = new Thickness(5, 0, 5, 0);
        categoryText.TextTrimming = TextTrimming.CharacterEllipsis;
        var icon = Ui.Glyph("archive");
        icon.Margin = new Thickness(0, 0, 5, 0);
        archive.Content = new DockPanel { Children = { icon, categoryText } };
        bar.Children.Add(archive);
        bar.SizeChanged += (_, args) =>
        {
            categoryText.Visibility = args.NewSize.Width < 155 * TypeSizes.Scale / 100.0 ? Visibility.Collapsed : Visibility.Visible;
            datePicker.Visibility = args.NewSize.Width < 132 * TypeSizes.Scale / 100.0 ? Visibility.Collapsed : Visibility.Visible;
        };
        Grid.SetRow(bar, 1);
        Layout.Children.Add(bar);
    }

    public void SetInfo(TextNoteInfo info)
    {
        SetTitle(info.Title);
        this.info = info;
        IndexDocument();
        displayedDate = info.Date;
        dateText.Text = info.Date.ToString("yyyy.MM.dd");
        datePicker.DisplayDate = info.Date.ToDateTime(TimeOnly.MinValue);
        datePicker.SelectedDate = datePicker.DisplayDate;
        categoryText.Text = info.Archive ?? "未归档";
        categoryText.ToolTip = info.Archive is null ? "归档到分类" : info.Archive + " · 更改或取消归档";
    }
}
