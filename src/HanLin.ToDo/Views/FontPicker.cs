using System;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HanLin.Base;

namespace HanLin.ToDo;

// Use the native selection, capture and automation model for both fonts and theme choices.
internal sealed class FontPicker : ComboBox
{
    private int initialIndex;

    public FontPicker(string[] labels, FontFamily[]? families, int index)
    {
        SetResourceReference(StyleProperty, "SoftChoice");
        MinHeight = Metrics.SizeFieldH;
        for (int i = 0; i < labels.Length; i++)
        {
            var item = new ComboBoxItem { Content = labels[i] };
            if (families != null)
                item.FontFamily = families[i];
            item.AutomationName(labels[i]);
            Items.Add(item);
        }
        if (families != null)
            SelectionChanged += (_, _) =>
            {
                if (SelectedItem is ComboBoxItem item)
                    FontFamily = item.FontFamily;
            };
        SelectedIndex = Math.Clamp(index, 0, labels.Length - 1);
        DropDownOpened += (_, _) => initialIndex = SelectedIndex;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // A held key must not open and immediately confirm the drop-down.
        if (e.Key is Key.Enter or Key.Space && Keyboard.Modifiers == ModifierKeys.None &&
            (!IsDropDownOpen || e.IsRepeat))
        {
            if (!e.IsRepeat)
                IsDropDownOpen = true;
            e.Handled = true;
            return;
        }
        // Arrow navigation can update SelectedIndex before the choice is confirmed.
        if (IsDropDownOpen && e.Key == Key.Escape)
            SelectedIndex = initialIndex;
        base.OnKeyDown(e);
    }
}
