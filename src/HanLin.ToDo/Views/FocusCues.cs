using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace HanLin.ToDo;

/// <summary>鼠标点击没有可聚焦控件的地方时释放键盘焦点，让按钮上的焦点描线随焦点一起消失。</summary>
public static class FocusCues
{
    public static void ReleaseFocusOnBlank(DependencyObject root, object? originalSource)
    {
        if (originalSource is DependencyObject source && !HasFocusableAncestor(root, source))
        {
            Keyboard.ClearFocus();
        }
    }

    private static bool HasFocusableAncestor(DependencyObject root, DependencyObject source)
    {
        for (DependencyObject? node = source; node is not null && !ReferenceEquals(node, root); node = ParentOf(node))
        {
            if (node is UIElement { Focusable: true, IsEnabled: true })
            {
                return true;
            }
        }
        return false;
    }

    private static DependencyObject? ParentOf(DependencyObject node) =>
        node is ContentElement content
            ? ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent
            : VisualTreeHelper.GetParent(node);
}
