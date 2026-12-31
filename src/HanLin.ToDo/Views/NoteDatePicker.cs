using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;

namespace HanLin.ToDo;

internal sealed class NoteDatePicker : DatePicker
{
    private TextBox? returnTo;

    public DateTime? DateAtOpen { get; private set; }

    public NoteDatePicker()
    {
        Language = XmlLanguage.GetLanguage("zh-CN");
        FirstDayOfWeek = DayOfWeek.Monday;
        SelectedDateFormat = DatePickerFormat.Short;
    }

    public void OpenFrom(TextBox input, KeyEventArgs args)
    {
        if (args.Key != Key.Tab || args.KeyboardDevice.Modifiers != ModifierKeys.None)
            return;
        returnTo = input;
        DisplayDate = SelectedDate ?? DateTime.Today;
        IsDropDownOpen = true;
        args.Handled = IsDropDownOpen;
    }

    protected override void OnCalendarOpened(RoutedEventArgs e)
    {
        DateAtOpen = SelectedDate;
        if (!SelectedDate.HasValue)
            DisplayDate = DateTime.Today;
        base.OnCalendarOpened(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || !IsDropDownOpen || e.KeyboardDevice.Modifiers != ModifierKeys.None)
            return;

        // 在日历收到按键前处理，避免同一次 Esc 继续关闭录入窗口。
        if (e.Key == Key.Escape)
        {
            SelectedDate = DateAtOpen;
            DisplayDate = DateAtOpen ?? DateTime.Today;
        }
        else if (e.OriginalSource is CalendarDayButton { DataContext: DateTime day })
        {
            // 清空日期后，WPF 可能仍从上次选中日移动。首次导航从眼前的焦点日开始。
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown)
            {
                SelectedDate ??= day;
                return;
            }
            if (e.Key != Key.Enter)
                return;
            SelectedDate = day;
        }
        else
            return;

        e.Handled = true;
        var input = returnTo;
        IsDropDownOpen = false;
        if (input is { IsVisible: true })
            input.Focus();
    }

    protected override void OnCalendarClosed(RoutedEventArgs e)
    {
        returnTo = null;
        base.OnCalendarClosed(e);
    }
}
