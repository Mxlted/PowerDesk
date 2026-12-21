using System.Windows.Interop;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Modules.WindowSizer.Models;
using static PowerDesk.Modules.WindowSizer.Services.NativeMethods;

namespace PowerDesk.Modules.WindowSizer.Services;

internal interface IHotkeyHost
{
    bool Open(HwndSourceHook hook);
    int? Register(int id, uint modifiers, uint key);
    bool Unregister(int id);
    void Close();
}

internal sealed record HotkeyRegistrationResult(int Registered, IReadOnlyList<(HotkeyBinding Binding, string Reason)> Failures);

internal sealed class HotkeyService(ILogger log, IHotkeyHost host) : IDisposable
{
    private const int FirstId = 0x9000;
    private const int LastId = 0xBFFF;
    private readonly Dictionary<int, HotkeyBinding> _idToBinding = new();
    private int _nextId = FirstId;
    private bool _disposed;

    public event EventHandler<HotkeyBinding>? HotkeyPressed;
    public int ActiveCount => _idToBinding.Count;

    public HotkeyRegistrationResult RegisterAll(IEnumerable<HotkeyBinding> bindings, IEnumerable<LayoutPreset> layouts)
    {
        var plan = WindowSizerLogic.PlanRegistrations(bindings, layouts);
        var failures = plan.Invalid.ToList();
        foreach (var dup in plan.Duplicates)
        {
            var existing = plan.ToRegister.First(b => WindowSizerLogic.SameChord(b, dup));
            failures.Add((dup, $"Already assigned to {existing.ActionLabel}. Disable that binding first."));
        }

        UiDispatcher.Invoke(() =>
        {
            if (_disposed) return;
            UnregisterAllCore();
            if (plan.ToRegister.Count == 0) return;
            bool available;
            try { available = host.Open(WndProc); }
            catch (Exception ex)
            {
                log.Error("Hotkey host unavailable", ex);
                host.Close();
                available = false;
            }

            foreach (var binding in plan.ToRegister)
            {
                var reason = available ? Register(binding) : "Hotkey host unavailable. Try Re-apply.";
                if (reason is not null) failures.Add((binding, reason));
            }
        });
        return new(ActiveCount, failures);
    }

    private string? Register(HotkeyBinding binding)
    {
        if (_idToBinding.Count == LastId - FirstId + 1) return "Too many active hotkeys.";

        // A queued WM_HOTKEY can still refer to a recently unregistered ID.
        int id;
        do
        {
            id = _nextId;
            _nextId = id == LastId ? FirstId : id + 1;
        } while (_idToBinding.ContainsKey(id));

        try
        {
            var mods = WindowSizerLogic.NormalizeModifiers(binding.Modifiers) | MOD_NOREPEAT;
            if (host.Register(id, mods, binding.VirtualKey) is int error)
            {
                var reason = WindowSizerLogic.DescribeRegisterFailure(error);
                log.Warn($"Hotkey register failed: {binding.DisplayText} ({binding.ActionLabel}): {reason}");
                return reason;
            }
            _idToBinding.Add(id, binding);
            return null;
        }
        catch (Exception ex)
        {
            log.Error($"Hotkey register threw for {binding.DisplayText}", ex);
            return "Registration failed. Try Re-apply.";
        }
    }

    public void UnregisterAll() => UiDispatcher.Invoke(UnregisterAllCore);

    private void UnregisterAllCore()
    {
        var ids = _idToBinding.Keys.ToArray();
        _idToBinding.Clear();
        bool failed = false;
        foreach (var id in ids)
        {
            try { if (!host.Unregister(id)) failed = true; }
            catch (Exception ex)
            {
                failed = true;
                log.Warn($"Hotkey unregister failed: {ex.Message}");
            }
        }
        if (failed && !_disposed)
        {
            log.Warn("Could not unregister every hotkey. Closing the owning window.");
            host.Close();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed || msg != WM_HOTKEY ||
            !_idToBinding.TryGetValue(unchecked((int)wParam), out var binding) || !binding.Enabled)
            return IntPtr.Zero;

        var chord = unchecked((uint)lParam);
        if (binding.VirtualKey != chord >> 16 ||
            WindowSizerLogic.NormalizeModifiers(binding.Modifiers) != WindowSizerLogic.NormalizeModifiers(chord))
            return IntPtr.Zero;

        handled = true;
        try { HotkeyPressed?.Invoke(this, binding); }
        catch (Exception ex) { log.Error("Hotkey handler", ex); }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HotkeyPressed = null;
        UiDispatcher.Invoke(() =>
        {
            UnregisterAllCore();
            host.Close();
        });
    }
}
