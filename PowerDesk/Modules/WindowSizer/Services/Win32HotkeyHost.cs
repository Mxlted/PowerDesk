using System.Runtime.InteropServices;
using System.Windows.Interop;
using PowerDesk.Core.Logging;
using static PowerDesk.Modules.WindowSizer.Services.NativeMethods;

namespace PowerDesk.Modules.WindowSizer.Services;

/// <summary>One UI-thread window owns every global registration.</summary>
internal sealed class Win32HotkeyHost(ILogger log) : IHotkeyHost
{
    private HwndSource? _source;

    public bool Open(HwndSourceHook hook)
    {
        if (_source is { IsDisposed: false } && _source.Handle != IntPtr.Zero) return true;
        Close();
        try
        {
            _source = new HwndSource(new HwndSourceParameters("PowerDesk.HotkeyHost")
            {
                ParentWindow = HWND_MESSAGE,
                WindowStyle = 0, ExtendedWindowStyle = 0,
                PositionX = 0, PositionY = 0, Width = 0, Height = 0,
            });
        }
        catch (Exception ex)
        {
            log.Warn($"Message-only hotkey host failed ({ex.Message}). Trying a hidden window.");
            _source = new HwndSource(0, 0, 0, 0, 0, "PowerDesk.HotkeyHost", IntPtr.Zero);
        }
        _source.AddHook(hook);
        return _source.Handle != IntPtr.Zero;
    }

    public int? Register(int id, uint modifiers, uint key)
        => RegisterHotKey(_source!.Handle, id, modifiers, key) ? null : Marshal.GetLastWin32Error();

    public bool Unregister(int id) => UnregisterHotKey(_source!.Handle, id);

    public void Close()
    {
        _source?.Dispose();
        _source = null;
    }
}
