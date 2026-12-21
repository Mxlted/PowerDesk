using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PowerDesk.Core.Services;
using PowerDesk.Modules.WindowSizer.Models;
using static PowerDesk.Modules.WindowSizer.Services.NativeMethods;

namespace PowerDesk.Modules.WindowSizer.Services;

internal sealed class Win32WindowApi(IconService icons) : IWindowApi
{
    private sealed record ProcessDetails(string Name, string Exe, long Created);

    public List<WindowInfo> EnumerateWindows(CancellationToken token)
    {
        var list = new List<WindowInfo>(64);
        var cache = new Dictionary<int, ProcessDetails>();
        using var dpi = PhysicalPixelScope.Enter();
        var completed = EnumWindows((handle, _) =>
        {
            if (token.IsCancellationRequested) return false;
            try
            {
                if (ReadCore(handle, cache) is { } row)
                {
                    row.Icon = icons.GetIcon(row.ExePath);
                    list.Add(row);
                }
            }
            catch { /* A window may disappear during enumeration. */ }
            return true;
        }, IntPtr.Zero);
        token.ThrowIfCancellationRequested();
        if (!completed) throw new InvalidOperationException("Windows could not list open windows.");
        return list;
    }

    public WindowInfo? Read(IntPtr handle)
    {
        using var dpi = PhysicalPixelScope.Enter();
        return ReadCore(handle, null);
    }

    private static WindowInfo? ReadCore(IntPtr handle, Dictionary<int, ProcessDetails>? cache)
    {
        if (handle == IntPtr.Zero) return null;
        var thread = GetWindowThreadProcessId(handle, out var pid);
        if (thread == 0 || pid == 0 || pid == Environment.ProcessId || !IsWindowVisible(handle) || IsCloaked(handle))
            return null;

        var style = GetWindowLongPtr(handle, GWL_EXSTYLE);
        if (!WindowSizerLogic.IsAltTabEligible(style, GetWindow(handle, GW_OWNER) != IntPtr.Zero)) return null;
        var windowClass = GetClassNameSafe(handle);
        if (WindowSizerLogic.IsShellClass(windowClass)) return null;
        var title = GetTitle(handle);
        if (string.IsNullOrWhiteSpace(title)) return null;

        if (cache is null || !cache.TryGetValue(pid, out var proc))
        {
            proc = DescribeProcess(pid);
            cache?.Add(pid, proc);
        }

        // Minimized coordinates are placeholders. Never use them as a preset or a resize origin.
        var minimized = IsIconic(handle);
        var rect = default(RECT);
        var insets = WindowSizerLogic.FrameInsets.Zero;
        if (!minimized)
        {
            if (!GetWindowRect(handle, out var outer)) return null;
            insets = GetFrameInsetsCore(handle, outer);
            rect = new(outer.Left + insets.Left, outer.Top + insets.Top,
                       outer.Right - insets.Right, outer.Bottom - insets.Bottom);
            if (rect.Width <= 0 || rect.Height <= 0) return null;
        }

        var monitor = MonitorFromWindow(handle, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) monitor = IntPtr.Zero;
        var maximized = IsZoomed(handle);
        if (GetWindowThreadProcessId(handle, out var currentPid) != thread || currentPid != pid) return null;
        return new WindowInfo
        {
            Handle = handle, ProcessId = pid, ThreadId = thread, ProcessCreated = proc.Created, WindowClass = windowClass,
            Title = title, ProcessName = proc.Name, ExePath = proc.Exe,
            X = rect.Left, Y = rect.Top, Width = rect.Width, Height = rect.Height, Insets = insets,
            IsTopmost = (style & WS_EX_TOPMOST) != 0, IsMinimized = minimized, IsMaximized = maximized,
            MonitorHandle = monitor, WorkArea = info.rcWork, Monitor = WindowSizerLogic.FriendlyMonitorName(info.szDevice),
        };
    }

    private static string GetTitle(IntPtr hWnd)
    {
        var len = GetWindowTextLength(hWnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetClassNameSafe(IntPtr hWnd)
    {
        try
        {
            var sb = new StringBuilder(256);
            return GetClassName(hWnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
        }
        catch { return string.Empty; }
    }

    /// <summary>
    /// Resolves process name and image path via QueryFullProcessImageName, which works for elevated processes
    /// where <c>Process.MainModule</c> throws. Falls back to <see cref="Process"/> for the name only.
    /// </summary>
    private static ProcessDetails DescribeProcess(int pid)
    {
        string exe = string.Empty;
        long created = 0;
        IntPtr h = IntPtr.Zero;
        try
        {
            h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                if (!GetProcessTimes(h, out created, out _, out _, out _)) created = 0;
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref size)) exe = sb.ToString(0, size);
            }
        }
        catch { }
        finally
        {
            if (h != IntPtr.Zero) { try { CloseHandle(h); } catch { } }
        }

        var name = WindowSizerLogic.ProcessNameFromPath(exe);
        if (name.Length == 0)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                name = p.ProcessName;
            }
            catch { }
        }
        return new(name, exe, created);
    }

    private static bool IsCloaked(IntPtr hWnd)
    {
        try
        {
            return DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
        }
        catch { return false; }
    }

    private static WindowSizerLogic.FrameInsets GetFrameInsetsCore(IntPtr hWnd, RECT windowRect)
    {
        try
        {
            int hr = DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT frame, Marshal.SizeOf<RECT>());
            if (hr != 0) return WindowSizerLogic.FrameInsets.Zero;
            return WindowSizerLogic.ComputeInsets(windowRect, frame);
        }
        catch { return WindowSizerLogic.FrameInsets.Zero; }
    }

    public List<(IntPtr handle, RECT work)> EnumerateMonitorWorkAreas()
    {
        using var dpi = PhysicalPixelScope.Enter();
        var list = new List<(IntPtr, RECT)>();
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(h, ref info)) return false;
            list.Add((h, info.rcWork));
            return true;
        }, IntPtr.Zero)) return [];
        return list;
    }

    public IntPtr Foreground => GetForegroundWindow();
    public void Show(IntPtr handle, int command) => ShowWindow(handle, command);
    public bool Activate(IntPtr handle) => SetForegroundWindow(handle);
    public bool Pin(IntPtr handle, bool topmost) =>
        SetWindowPos(handle, topmost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
                     SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    public bool Position(IntPtr handle, RECT outer)
    {
        using var dpi = PhysicalPixelScope.Enter();
        return SetWindowPos(handle, IntPtr.Zero, outer.Left, outer.Top, outer.Width, outer.Height,
                            SWP_NOZORDER | SWP_NOACTIVATE);
    }
}
