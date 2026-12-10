using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace HanLin.ToDo;

internal sealed class MousePressObserver : IDisposable
{
    private const int MouseLowLevelHook = 14;
    private readonly Action<Point> pressed;
    private readonly MouseHook callback;
    private IntPtr handle;

    public MousePressObserver(Action<Point> pressed)
    {
        this.pressed = pressed;
        callback = ObservePress;
        handle = SetWindowsHookExW(MouseLowLevelHook, callback, GetModuleHandleW(null), 0);
    }

    private IntPtr ObservePress(int code, IntPtr message, IntPtr data)
    {
        if (code == 0 && message.ToInt32() is 0x0201 or 0x0204 or 0x0207 or 0x020B)
        {
            // MSLLHOOKSTRUCT starts with the cursor position in screen coordinates.
            var point = Marshal.PtrToStructure<Native.Point>(data);
            pressed(new Point(point.X, point.Y));
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    public void Dispose()
    {
        if (handle == IntPtr.Zero)
            return;
        UnhookWindowsHookEx(handle);
        handle = IntPtr.Zero;
    }

    private delegate IntPtr MouseHook(int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SetWindowsHookExW(int kind, MouseHook callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);
}
