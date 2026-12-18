using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace FlyBox;

static class Desktop
{
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(nint hwnd, nint order, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(nint hwnd, out RectI rect);
    [StructLayout(LayoutKind.Sequential)]
    struct RectI { public int L, T, R, B; }
    public static nint Handle(this Window w) => new WindowInteropHelper(w).Handle;
    public static Rectangle Bounds(this Window w)
    {
        GetWindowRect(w.Handle(), out var r);
        return Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
    }

    public static Point Clamp(Point p, Rectangle work, int width, int height) =>
        new(Math.Clamp(p.X, work.Left, Math.Max(work.Left, work.Right - width)),
            Math.Clamp(p.Y, work.Top, Math.Max(work.Top, work.Bottom - height)));

    public static void MoveTo(this Window w, Point p) =>
        SetWindowPos(w.Handle(), 0, p.X, p.Y, 0, 0, 0x15);
}
