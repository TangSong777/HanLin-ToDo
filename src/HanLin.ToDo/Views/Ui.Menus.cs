using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace HanLin.ToDo;

internal static partial class Ui
{
    internal static MenuItem MenuEntry(string label, string icon, Action? run = null, string gesture = "")
    {
        var header = Text(label);
        header.TextTrimming = TextTrimming.CharacterEllipsis;
        var item = new MenuItem
        {
            Header = header,
            Icon = Glyph(icon),
            Style = (Style)Application.Current.FindResource("SoftMenuItem")
        };
        item.AutomationName(label);
        if (gesture.Length > 0)
        {
            item.InputGestureText = gesture;
            AutomationProperties.SetAcceleratorKey(item, gesture);
        }
        if (run != null) item.Click += (_, _) => run();
        return item;
    }

    // The native ScrollHere command uses the original click on the track.
    // Route all actions to that scrollbar, including inside a menu or popup.
    private static void OnScrollMenuOpening(object sender, ContextMenuEventArgs args)
    {
        if (sender is not ScrollBar bar || args.Handled) return;
        var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("SoftMenu") };
        void Add(string title, string icon, RoutedCommand command, int angle = 0)
        {
            var item = MenuEntry(title, icon);
            if (angle != 0 && item.Icon is FrameworkElement glyph)
            {
                glyph.RenderTransformOrigin = new Point(0.5, 0.5);
                glyph.RenderTransform = new System.Windows.Media.RotateTransform(angle);
            }
            item.Command = command;
            item.CommandTarget = bar;
            menu.Items.Add(item);
        }
        void Divide() => menu.Items.Add(new Separator { Style = (Style)Application.Current.FindResource("SoftMenuDivider") });
        Add("滚动到此处", "scroll-here", ScrollBar.ScrollHereCommand);
        Divide();
        if (bar.Orientation == Orientation.Vertical)
        {
            Add("顶部", "scroll-top", ScrollBar.ScrollToTopCommand);
            Add("底部", "scroll-top", ScrollBar.ScrollToBottomCommand, 180);
            Divide();
            Add("向上翻页", "page-up", ScrollBar.PageUpCommand);
            Add("向下翻页", "page-up", ScrollBar.PageDownCommand, 180);
            Divide();
            Add("向上滚动", "up", ScrollBar.LineUpCommand);
            Add("向下滚动", "down", ScrollBar.LineDownCommand);
        }
        else
        {
            Add("最左端", "scroll-top", ScrollBar.ScrollToLeftEndCommand, -90);
            Add("最右端", "scroll-top", ScrollBar.ScrollToRightEndCommand, 90);
            Divide();
            Add("向左翻页", "page-up", ScrollBar.PageLeftCommand, -90);
            Add("向右翻页", "page-up", ScrollBar.PageRightCommand, 90);
            Divide();
            Add("向左滚动", "left", ScrollBar.LineLeftCommand);
            Add("向右滚动", "right", ScrollBar.LineRightCommand);
        }
        OpenMenu(menu, bar, args);
    }

    private static void OnInputMenuOpening(object sender, ContextMenuEventArgs args)
    {
        if (sender is TextBox { ContextMenu: null } input && !args.Handled)
        {
            SetupEditMenu(input);
            ShowEditMenu(input, args);
        }
    }

    internal static ContextMenu SetupEditMenu(Control target)
    {
        var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("SoftMenu") };
        void Add(string label, string icon, RoutedCommand command)
        {
            var item = MenuEntry(label, icon);
            item.Command = command;
            item.CommandTarget = target;
            menu.Items.Add(item);
        }
        bool readOnly = target is TextBoxBase { IsReadOnly: true };
        if (!readOnly)
        {
            Add("撤销", "undo", ApplicationCommands.Undo);
            Add("重做", "redo", ApplicationCommands.Redo);
            menu.Items.Add(new Separator { Style = (Style)Application.Current.FindResource("SoftMenuDivider") });
            Add("剪切", "cut", ApplicationCommands.Cut);
        }
        Add("复制", "copy", ApplicationCommands.Copy);
        if (!readOnly) Add("粘贴", "paste", ApplicationCommands.Paste);
        Add("全选", "select", ApplicationCommands.SelectAll);
        target.ContextMenu = menu;
        target.ContextMenuOpening += ShowEditMenu;
        return menu;
    }

    private static void ShowEditMenu(object sender, ContextMenuEventArgs args)
    {
        if (!args.Handled && sender is Control { ContextMenu: { IsOpen: false } menu } target)
            OpenMenu(menu, target, args);
    }

    private static void OpenMenu(ContextMenu menu, FrameworkElement target, ContextMenuEventArgs args)
    {
        args.Handled = true;
        menu.PlacementTarget = target;
        menu.Placement = args.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
}
