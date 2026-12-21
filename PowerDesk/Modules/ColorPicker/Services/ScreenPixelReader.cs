using System.Drawing;
using System.Runtime.InteropServices;
using PhysicalPixelScope = PowerDesk.Modules.WindowSizer.Services.NativeMethods.PhysicalPixelScope;

namespace PowerDesk.Modules.ColorPicker.Services;

internal interface IScreenPixelReader
{
    Point? CursorPosition();
    Point ClickPosition();
    int ReadColorRef(int x, int y);
}

internal sealed class ScreenPixelReader : IScreenPixelReader
{
    public Point? CursorPosition() => GetPhysicalCursorPos(out var point) ? point : null;

    public Point ClickPosition() => DecodePosition(GetMessagePos());

    // Both halves of the mouse message are signed, including on displays left of or above primary.
    internal static Point DecodePosition(uint position) =>
        new(unchecked((short)position), unchecked((short)(position >> 16)));

    public int ReadColorRef(int x, int y)
    {
        using var dpi = PhysicalPixelScope.Enter();
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return -1;
        try { return GetPixel(dc, x, y); }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicalCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern uint GetMessagePos();

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern int GetPixel(IntPtr hdc, int x, int y);
}
