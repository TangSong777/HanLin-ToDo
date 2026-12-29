using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace HanLin.ToDo;

// Modeless editors keep their drafts when the tray hides them. Only a WPF
// Show/Hide request should change their visibility, including an explicit shortcut.
internal abstract class TrayWindow : Window
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessage);
    }

    private IntPtr WindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (Native.HandleMinimize(window, message, wParam))
            handled = true;
        else if (message == Native.WindowPosChanging)
        {
            var change = Marshal.PtrToStructure<Native.WindowPos>(lParam);
            if (change.ConstrainVisibility(Visibility == Visibility.Visible))
                Marshal.StructureToPtr(change, lParam, false);
        }
        return IntPtr.Zero;
    }
}
