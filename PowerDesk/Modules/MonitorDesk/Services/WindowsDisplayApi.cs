using System.ComponentModel;
using System.Runtime.InteropServices;
using PowerDesk.Modules.MonitorDesk.Models;
using static PowerDesk.Modules.WindowSizer.Services.NativeMethods;

namespace PowerDesk.Modules.MonitorDesk.Services;

internal sealed class WindowsDisplayApi : IDisplayApi
{
    private const int EnumCurrentSettings = -1;
    private const int MonitorInfoPrimary = 1;
    private const int DmPosition = 0x00000020;
    private const int CdsUpdateRegistry = 0x00000001;
    private const int CdsSetPrimary = 0x00000010;
    private const int CdsNoReset = 0x10000000;

    // Take a fresh snapshot for every preflight and readback, even when a display change
    // notification has not yet reached the UI thread.
    public IReadOnlyList<MonitorInfo> Read()
    {
        using var dpi = PhysicalPixelScope.Enter();
        var handles = new List<IntPtr>();
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr _, ref RECT _, IntPtr _) =>
            {
                handles.Add(handle);
                return true;
            }, IntPtr.Zero))
            throw new InvalidOperationException("Could not enumerate the connected displays.");

        var monitors = new List<MonitorInfo>();
        foreach (var handle in handles)
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(handle, ref info))
                throw new InvalidOperationException("A display became unavailable while reading the layout.");
            var mode = ReadCurrentMode(info.szDevice);
            monitors.Add(new MonitorInfo
            {
                DeviceName = info.szDevice,
                DisplayNumber = MonitorLayoutLogic.DisplayNumberOrIndex(info.szDevice, monitors.Count),
                IsPrimary = (info.dwFlags & MonitorInfoPrimary) != 0,
                X = info.rcMonitor.Left, Y = info.rcMonitor.Top,
                Width = info.rcMonitor.Width, Height = info.rcMonitor.Height,
                WorkX = info.rcWork.Left, WorkY = info.rcWork.Top,
                WorkWidth = info.rcWork.Width, WorkHeight = info.rcWork.Height,
                BitsPerPixel = mode.dmBitsPerPel,
            });
        }
        return monitors.OrderBy(m => m.DisplayNumber).ThenBy(m => m.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public int Stage(MonitorLayoutDisplay display)
    {
        var mode = ReadCurrentMode(display.DeviceName);
        if (mode.dmPelsWidth != display.Width || mode.dmPelsHeight != display.Height)
            throw new InvalidOperationException("The display resolution changed.");
        mode.dmFields = DmPosition;
        mode.dmPosition.X = display.X;
        mode.dmPosition.Y = display.Y;
        var flags = CdsUpdateRegistry | CdsNoReset | (display.IsPrimary ? CdsSetPrimary : 0);
        return ChangeDisplaySettingsEx(display.DeviceName, ref mode, IntPtr.Zero, flags, IntPtr.Zero);
    }

    public int Commit() => ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);

    private static DEVMODE ReadCurrentMode(string deviceName)
    {
        var mode = CreateDevMode();
        if (!EnumDisplaySettings(deviceName, EnumCurrentSettings, ref mode))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not read display settings for {deviceName}.");
        return mode;
    }

    private static DEVMODE CreateDevMode()
    {
        var mode = new DEVMODE
        {
            dmDeviceName = new string('\0', 32),
            dmFormName = new string('\0', 32),
        };
        mode.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        return mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTL
    {
        public int X;
        public int Y;
    }

    /// <summary>DEVMODEW with the display branch of the union expanded (220 bytes, Pack 8 is safe here).</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public int dmFields;
        public POINTL dmPosition;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;

        public ushort dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int ChangeDisplaySettingsEx(
        string? deviceName,
        ref DEVMODE devMode,
        IntPtr hwnd,
        int flags,
        IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int ChangeDisplaySettingsEx(
        string? deviceName,
        IntPtr devMode,
        IntPtr hwnd,
        int flags,
        IntPtr lParam);
}
