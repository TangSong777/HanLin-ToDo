using System.Windows;
using System.Windows.Controls;

namespace HanLin.ToDo;

internal sealed class DesktopResizeViewport : Decorator
{
    private Rect? slot;

    public void SetSlot(Rect? bounds)
    {
        if (slot == bounds)
            return;
        bool resized = slot?.Size != bounds?.Size;
        slot = bounds;
        if (resized)
            InvalidateMeasure();
        else
            InvalidateArrange();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (slot is not { } bounds)
            return base.MeasureOverride(availableSize);
        Child?.Measure(bounds.Size);
        return new Size();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (slot is not { } bounds)
            return base.ArrangeOverride(finalSize);
        Child?.Arrange(bounds);
        return finalSize;
    }
}
