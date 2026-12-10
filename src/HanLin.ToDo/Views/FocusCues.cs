using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace HanLin.ToDo;

/// <summary>点击空白处时清除控件焦点，窗口有快捷键时可将焦点交还给窗口。</summary>
public static class FocusCues
{
    public static void ReleaseFocusOnBlank(DependencyObject root, object? originalSource, IInputElement? fallback = null)
    {
        if (originalSource is DependencyObject source && !HasFocusableAncestor(root, source, fallback))
        {
            if (fallback is null)
                Keyboard.ClearFocus();
            else
                Keyboard.Focus(fallback);
        }
    }

    private static bool HasFocusableAncestor(DependencyObject root, DependencyObject source, IInputElement? fallback)
    {
        for (DependencyObject? node = source; node is not null && !ReferenceEquals(node, root); node = ParentOf(node))
        {
            if (!ReferenceEquals(node, fallback) && node is UIElement { Focusable: true, IsEnabled: true })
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
