using PowerDesk.Modules.WindowSizer.Models;
using static PowerDesk.Modules.WindowSizer.Services.NativeMethods;

namespace PowerDesk.Modules.WindowSizer.Services;

internal interface IWindowApi
{
    List<WindowInfo> EnumerateWindows(CancellationToken token);
    WindowInfo? Read(IntPtr handle);
    List<(IntPtr handle, RECT work)> EnumerateMonitorWorkAreas();
    IntPtr Foreground { get; }
    void Show(IntPtr handle, int command);
    bool Activate(IntPtr handle);
    bool Pin(IntPtr handle, bool topmost);
    bool Position(IntPtr handle, RECT outer);
}

internal enum WindowOutcome { Success, Unavailable, Refused, Minimized, NoOtherMonitor, BoundsMismatch }

/// <summary>Only act on a freshly identified target. Each native change can invalidate the previous snapshot.</summary>
public sealed class WindowService
{
    public enum SnapEdge { Left, Right, Top, Bottom }

    private readonly IWindowApi _api;

    internal WindowService(IWindowApi api) => _api = api;

    internal List<WindowInfo> EnumerateWindows(CancellationToken token) => _api.EnumerateWindows(token);

    // A missing owner and an inaccessible owner are both unsafe for actions and capture.
    private WindowInfo? Read(IntPtr? handle)
    {
        try
        {
            var target = _api.Read(handle ?? _api.Foreground);
            return target is { CanIdentify: true } ? target : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal WindowInfo? Foreground() => Read(null);

    internal WindowInfo? Current(WindowInfo expected)
    {
        var current = Read(expected.Handle);
        return WindowSizerLogic.SameWindow(expected, current) ? current : null;
    }

    internal WindowOutcome Maximize(WindowInfo target) => ChangeState(target, maximize: true);
    internal WindowOutcome Restore(WindowInfo target) => ChangeState(target, maximize: false);

    private WindowOutcome ChangeState(WindowInfo target, bool maximize)
    {
        var live = Current(target);
        if (live is null) return WindowOutcome.Unavailable;
        if (!live.IsMinimized && live.IsMaximized == maximize) return WindowOutcome.Success;

        // ShowWindow returns the previous visibility, so check the resulting state explicitly.
        _api.Show(live.Handle, maximize ? SW_MAXIMIZE : SW_RESTORE);
        var after = Current(target);
        // A minimized window may return to its previous maximized state first.
        if (!maximize && live.IsMinimized && after is { IsMinimized: false, IsMaximized: true })
        {
            _api.Show(after.Handle, SW_RESTORE);
            after = Current(target);
        }
        if (after is null) return WindowOutcome.Unavailable;
        return !after.IsMinimized && after.IsMaximized == maximize ? WindowOutcome.Success : WindowOutcome.Refused;
    }

    internal WindowOutcome BringToFront(WindowInfo target)
    {
        var live = Current(target);
        if (live is null) return WindowOutcome.Unavailable;
        if (live.IsMinimized)
        {
            _api.Show(live.Handle, SW_RESTORE);
            live = Current(target);
            if (live is null) return WindowOutcome.Unavailable;
            if (live.IsMinimized) return WindowOutcome.Refused;
        }
        if (!_api.Activate(live.Handle)) return WindowOutcome.Refused;
        if (Current(target) is null) return WindowOutcome.Unavailable;
        return _api.Foreground == live.Handle ? WindowOutcome.Success : WindowOutcome.Refused;
    }

    internal WindowOutcome SetTopmost(WindowInfo target, bool topmost)
    {
        if (Current(target) is null) return WindowOutcome.Unavailable;
        if (!_api.Pin(target.Handle, topmost)) return WindowOutcome.Refused;
        var after = Current(target);
        if (after is null) return WindowOutcome.Unavailable;
        return after.IsTopmost == topmost ? WindowOutcome.Success : WindowOutcome.Refused;
    }

    internal WindowOutcome MoveAndResize(WindowInfo target, int x, int y, int width, int height, bool allowMinimized = true)
        => Position(target, _ => new RECT(x, y, x + width, y + height), allowMinimized);

    internal WindowOutcome Resize(WindowInfo target, int width, int height)
        => Position(target, w => new RECT(w.X, w.Y, w.X + width, w.Y + height));

    internal WindowOutcome Center(WindowInfo target) => Position(target, w =>
    {
        if (w.MonitorHandle == IntPtr.Zero) return default;
        var (x, y) = WindowSizerLogic.CenterOrigin(w.WorkArea, w.Width, w.Height);
        return new RECT(x, y, x + w.Width, y + w.Height);
    });

    internal WindowOutcome Snap(WindowInfo target, SnapEdge edge)
        => Position(target, w => w.MonitorHandle == IntPtr.Zero ? default : WindowSizerLogic.SnapRect(w.WorkArea, edge));

    internal WindowOutcome MoveToNextMonitor(WindowInfo target)
    {
        var monitors = _api.EnumerateMonitorWorkAreas();
        if (monitors.Count == 1) return WindowOutcome.NoOtherMonitor;
        var live = Current(target);
        if (live is null) return WindowOutcome.Unavailable;
        int index = monitors.FindIndex(m => m.handle == live.MonitorHandle);
        if (index < 0) return WindowOutcome.Refused;
        var destination = monitors[(index + 1) % monitors.Count].work;
        var result = Position(live, w => WindowSizerLogic.TranslateToWorkArea(
            new RECT(w.X, w.Y, w.X + w.Width, w.Y + w.Height), w.WorkArea, destination));
        return result == WindowOutcome.Success && live.IsMaximized ? Maximize(target) : result;
    }

    private WindowOutcome Position(WindowInfo target, Func<WindowInfo, RECT> bounds, bool allowMinimized = true)
    {
        var live = Current(target);
        if (live is null) return WindowOutcome.Unavailable;
        if (live.IsMinimized && !allowMinimized) return WindowOutcome.Minimized;
        if (live.IsMinimized || live.IsMaximized)
        {
            var result = Restore(live);
            if (result != WindowOutcome.Success) return result;
            live = Current(target);
            if (live is null) return WindowOutcome.Unavailable;
        }

        var desired = bounds(live);
        if (desired.Width < WindowSizerLogic.MinWindowSize || desired.Height < WindowSizerLogic.MinWindowSize ||
            desired.Right <= desired.Left || desired.Bottom <= desired.Top) return WindowOutcome.Refused;

        // Moving between DPI scales can change the invisible resize borders. Correct once using the new frame.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (live.IsMaximized || live.IsMinimized) return WindowOutcome.Refused;
            var outer = WindowSizerLogic.ToWindowRect(desired.Left, desired.Top, desired.Width, desired.Height, live.Insets);
            if (outer.Right <= outer.Left || outer.Bottom <= outer.Top || outer.Width <= 0 || outer.Height <= 0 ||
                !_api.Position(live.Handle, outer)) return WindowOutcome.Refused;

            var after = Current(target);
            if (after is null) return WindowOutcome.Unavailable;
            if (!after.IsMinimized && !after.IsMaximized && after.X == desired.Left && after.Y == desired.Top &&
                after.Width == desired.Width && after.Height == desired.Height) return WindowOutcome.Success;
            if (after.Insets == live.Insets) break;
            live = after;
        }
        return WindowOutcome.BoundsMismatch;
    }
}
