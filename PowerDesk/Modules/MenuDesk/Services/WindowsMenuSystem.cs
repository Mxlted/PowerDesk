using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Modules.MenuDesk.Models;
using PowerDesk.Modules.WindowSizer.Services;

namespace PowerDesk.Modules.MenuDesk.Services;

/// <summary>The live registry, app packages and Explorer.</summary>
internal sealed class WindowsMenuSystem(ILogger log, IconService icons) : IMenuSystem
{
    private readonly MenuRegistry _registry = MenuRegistry.Open();

    public MenuScan Scan() => new MenuScanner(log, _registry, new()
    {
        FileTypes = CurrentFileTypes,
        Apps = () => PackagedMenus.Read(log),
        Icon = icons.GetIcon,
        Text = ResolveText,
    }).Scan();

    public MenuSwitchState? Read(MenuSwitch target) => _registry.Read(target);
    public void Write(MenuSwitch target, bool on, string name) => _registry.Write(target, on, name);
    public MenuKeyCopy? Copy(bool forEveryone, string path) => _registry.Copy(forEveryone, path);
    public void Delete(MenuKeyCopy copy) => _registry.Delete(copy);
    public void Restore(MenuKeyCopy copy) => _registry.Restore(copy);
    public void Forget(MenuKeyCopy copy) => _registry.Forget(copy);

    public void NotifyChanged() => SHChangeNotify(AssociationsChanged, 0, 0, 0);

    /// <summary>Asks Windows which app opens each extension, because the user's choice overrides the registered default.</summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<string>> CurrentFileTypes()
    {
        var types = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        using var registry = MenuRegistry.Open(); // This runs beside the scan, which has its own.
        var text = new char[512];
        foreach (var extension in registry.Names().Where(n => n.Length > 1 && n[0] == '.'))
        {
            var length = (uint)text.Length;
            if (AssocQueryString(IgnoreUnknown, ProgId, extension, null, text, ref length) != 0 || length < 2) continue;
            var name = new string(text, 0, (int)length - 1);
            if (!types.TryGetValue(name, out var extensions)) types.Add(name, extensions = []);
            extensions.Add(extension.ToLowerInvariant());
        }
        return types.ToDictionary(t => t.Key, t => (IReadOnlyList<string>)t.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static string? ResolveText(string? text)
    {
        if (text is not ['@', ..]) return text;
        var resolved = new char[1024];
        if (SHLoadIndirectString(text, resolved, (uint)resolved.Length, 0) != 0) return null;
        return new string(resolved, 0, Math.Max(0, Array.IndexOf(resolved, '\0')));
    }

    // ---------------------------------------------------------------- Explorer

    /// <summary>When the running desktop shell started, or null when that cannot be read.</summary>
    public DateTime? ExplorerStarted
    {
        get
        {
            try
            {
                using var shell = FindShell();
                return shell?.StartTime;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return null; }
        }
    }

    /// <summary>
    /// Closes and restarts the desktop shell through Restart Manager, as installers do. Nothing is forced, and Windows only
    /// closes it when it has registered to be started again.
    /// </summary>
    public void RestartExplorer()
    {
        try
        {
            using var shell = FindShell();
            if (shell is null) return;
            var others = OtherFolderWindows(shell);
            CloseAndRestart(shell);
            foreach (var (window, owner) in others) // Windows can reuse the handle of a window that closed meanwhile.
                if (NativeMethods.GetWindowThreadProcessId(window, out var id) != 0 && id == owner) PostMessage(window, CloseWindow, 0, 0);
        }
        // Without the shell there is no taskbar or desktop, so never leave without one.
        finally { StartExplorerIfMissing(); }
    }

    private static Process? FindShell()
    {
        var window = GetShellWindow();
        if (window == 0 || NativeMethods.GetWindowThreadProcessId(window, out var id) == 0) return null;
        try { return Process.GetProcessById(id); }
        catch (ArgumentException) { return null; } // It closed in between.
    }

    /// <summary>Folder windows can run in Explorer processes of their own, which keep the old menu until they close.</summary>
    private static List<(nint Window, int Owner)> OtherFolderWindows(Process shell)
    {
        var others = Process.GetProcessesByName(shell.ProcessName).Select(p => p.Id).Where(id => id != shell.Id).ToHashSet();
        var windows = new List<(nint, int)>();
        var name = new StringBuilder(256);
        NativeMethods.EnumWindows((window, _) =>
        {
            if (NativeMethods.GetClassName(window, name, name.Capacity) > 0 && name.ToString() == "CabinetWClass" &&
                NativeMethods.GetWindowThreadProcessId(window, out var id) != 0 && others.Contains(id)) windows.Add((window, id));
            return true;
        }, 0);
        return windows;
    }

    private void CloseAndRestart(Process shell)
    {
        Check(RmStartSession(out var session, 0, new StringBuilder(SessionKeyLength + 1)));
        try
        {
            Check(RmRegisterResources(session, 0, null, 1, [new UniqueProcess(shell)], 0, null));
            var closed = RmShutdown(session, OnlyRegistered, 0);
            if (closed is FailShutdown or FailNoAction)
                throw new InvalidOperationException("File Explorer did not close. Finish any copies or open dialogs, then try again.");
            Check(closed);
            var restarted = RmRestart(session, 0, 0);
            if (restarted != 0) log.Warn($"Restart File Explorer: {new Win32Exception(restarted).Message}");
        }
        finally { RmEndSession(session); }
    }

    private static void Check(int result)
    {
        if (result != 0) throw new Win32Exception(result);
    }

    private static void StartExplorerIfMissing()
    {
        if (WaitForShell()) return;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using var started = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
        WaitForShell(); // The restart notice clears once the new shell can be found.
    }

    private static bool WaitForShell()
    {
        for (var wait = 0; wait < 50; wait++)
        {
            if (GetShellWindow() != 0) return true;
            Thread.Sleep(200);
        }
        return false;
    }

    // ---------------------------------------------------------------- Windows API

    private const int AssociationsChanged = 0x08000000; // SHCNE_ASSOCCHANGED
    private const uint IgnoreUnknown = 0x400;           // ASSOCF_INIT_IGNOREUNKNOWN
    private const uint ProgId = 20;                     // ASSOCSTR_PROGID
    private const uint OnlyRegistered = 0x10;           // RmShutdownOnlyRegistered
    private const int FailNoAction = 350;
    private const int FailShutdown = 351;
    private const int SessionKeyLength = 32;
    private const uint CloseWindow = 0x10;              // WM_CLOSE

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct UniqueProcess
    {
        private readonly uint _id;
        private readonly uint _startLow, _startHigh; // FILETIME

        public UniqueProcess(Process process)
        {
            var start = process.StartTime.ToFileTime();
            (_id, _startLow, _startHigh) = ((uint)process.Id, (uint)start, (uint)(start >> 32));
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int change, uint flags, nint item1, nint item2);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "AssocQueryStringW")]
    private static extern int AssocQueryString(uint flags, uint kind, string association, string? extra, [Out] char[] text, ref uint length);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string source, [Out] char[] text, uint length, nint reserved);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, uint message, nint wide, nint data);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint fileCount, string[]? files,
        uint processCount, [In] UniqueProcess[] processes, uint serviceCount, string[]? services);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmShutdown(uint session, uint flags, nint status);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmRestart(uint session, uint flags, nint status);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
