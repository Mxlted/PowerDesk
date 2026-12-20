using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Modules.StartupPilot.Models;
using Task = System.Threading.Tasks.Task;
using ScheduledTask = Microsoft.Win32.TaskScheduler.Task;

namespace PowerDesk.Modules.StartupPilot.Services;

internal sealed class StartupScanResult(ILogger log)
{
    public List<StartupItem> Items { get; } = new(128);
    public HashSet<StartupSource> FailedSources { get; } = new();

    public void SafeAdd(StartupSource source, Func<IEnumerable<StartupItem>> read)
    {
        try { Items.AddRange(read()); }
        catch (Exception ex) { Failed(source, ex); }
    }

    // An unreadable individual item need not prevent reading the next one.
    public StartupItem? TryRead(StartupSource source, Func<StartupItem?> read)
    {
        try { return read(); }
        catch (Exception ex) { Failed(source, ex); return null; }
    }

    private void Failed(StartupSource source, Exception ex)
    {
        FailedSources.Add(source);
        log.Warn($"Startup scan ({source}): {ex.Message}");
    }
}

/// <summary>
/// Enumerates every Windows-recognised autorun location and returns a unified list of <see cref="StartupItem"/>.
/// Each enumeration is defensive: a failure in one source never poisons the others.
/// </summary>
public sealed class StartupScanner
{
    private readonly ILogger _log;
    private readonly IconService _icons;

    public StartupScanner(ILogger log, IconService icons)
    {
        _log = log;
        _icons = icons;
    }

    internal Task<StartupScanResult> ScanAsync(bool includeMicrosoft) =>
        Task.Run(() => Scan(includeMicrosoft));

    private StartupScanResult Scan(bool includeMicrosoft)
    {
        var scan = new StartupScanResult(_log);
        foreach (var (hive, path, scope) in RegistryKeys)
        {
            scan.SafeAdd(StartupSource.Registry, () => ScanRegistryKey(scan, hive, path, scope, includeMicrosoft));
            scan.SafeAdd(StartupSource.Registry, () => ScanRegistryKey(scan, hive,
                StartupPilotLogic.AutorunsDisabledKeyFor(path), scope, includeMicrosoft));
        }
        foreach (var (folder, scope, admin) in StartupFolders)
        {
            scan.SafeAdd(StartupSource.StartupFolder, () => ScanStartupFolder(scan, folder, scope, admin, includeMicrosoft, disabled: false));
            scan.SafeAdd(StartupSource.StartupFolder, () => ScanStartupFolder(scan, folder, scope, admin, includeMicrosoft, disabled: true));
        }
        scan.SafeAdd(StartupSource.TaskScheduler, () => ScanTaskScheduler(scan, includeMicrosoft));
        scan.SafeAdd(StartupSource.Service, () => ScanServices(scan, includeMicrosoft));
        foreach (var item in scan.Items) Decorate(item);
        return scan;
    }

    private static RegistryKey OpenBase(RegistryHive hive) =>
        // HKLM: force Registry64 so we read the real 64-bit keys; the Wow6432Node paths are listed
        // explicitly so WoW redirection must not fold them in. HKCU\Software is never redirected.
        RegistryKey.OpenBaseKey(hive, hive == RegistryHive.LocalMachine ? RegistryView.Registry64 : RegistryView.Default);

    // ---------- Registry ----------

    private static readonly (RegistryHive Hive, string Path, string Scope)[] RegistryKeys =
    {
        (RegistryHive.CurrentUser,  StartupPilotLogic.RunKey,       "HKCU\\Run"),
        (RegistryHive.CurrentUser,  StartupPilotLogic.RunOnceKey,   "HKCU\\RunOnce"),
        (RegistryHive.LocalMachine, StartupPilotLogic.RunKey,       "HKLM\\Run"),
        (RegistryHive.LocalMachine, StartupPilotLogic.RunOnceKey,   "HKLM\\RunOnce"),
        (RegistryHive.LocalMachine, StartupPilotLogic.Run32Key,     "HKLM\\Run (Wow64)"),
        (RegistryHive.LocalMachine, StartupPilotLogic.RunOnce32Key, "HKLM\\RunOnce (Wow64)"),
    };

    private static IEnumerable<StartupItem> ScanRegistryKey(StartupScanResult scan, RegistryHive hive,
        string path, string scope, bool includeMicrosoft)
    {
        using var baseKey = OpenBase(hive);
        using var key = baseKey.OpenSubKey(path, writable: false);
        if (key is null) yield break;

        foreach (var name in key.GetValueNames())
        {
            if (name.Length == 0) continue;
            var item = scan.TryRead(StartupSource.Registry, () => ReadRegistryItem(key, hive, path, scope, name));
            if (item is not null && (includeMicrosoft || !StartupPilotLogic.LooksLikeMicrosoft(item.CommandLine, name)))
                yield return item;
        }
    }

    private static StartupItem ReadRegistryItem(RegistryKey key, RegistryHive hive, string path, string scope, string name)
    {
        var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string
            ?? throw new IOException($"Could not read startup command '{name}'.");
        var kind = key.GetValueKind(name);
        var command = kind == RegistryValueKind.ExpandString ? Environment.ExpandEnvironmentVariables(raw) : raw;
        var approved = StartupPilotLogic.StartupApprovedSubkeyForRegistryPath(path);
        return new StartupItem
        {
            Source = StartupSource.Registry,
            Scope = scope,
            Name = name,
            CommandLine = command,
            SourceVersion = $"{kind}|{raw}",
            TargetPath = ExtractExecutablePath(command),
            Enabled = !StartupPilotLogic.IsAutorunsDisabledKey(path) &&
                (approved is null || ReadStartupApprovedState(hive, approved, name)),
            Locator = StartupPilotLogic.FormatRegistryLocator(hive, path, name),
            RequiresAdmin = hive == RegistryHive.LocalMachine,
        };
    }

    // ---------- Startup folders ----------

    private static readonly (Environment.SpecialFolder Folder, string Scope, bool Admin)[] StartupFolders =
    {
        (Environment.SpecialFolder.Startup, "Startup (User)", false),
        (Environment.SpecialFolder.CommonStartup, "Startup (All Users)", true),
    };

    private static IEnumerable<StartupItem> ScanStartupFolder(StartupScanResult scan, Environment.SpecialFolder folder,
        string scope, bool admin, bool includeMicrosoft, bool disabled)
    {
        var path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(path)) throw new IOException($"Could not locate {scope}.");
        if (disabled) path = Path.Combine(path, "Disabled");

        string[] files;
        try { files = Directory.GetFiles(path); }
        catch (DirectoryNotFoundException) { yield break; } // The folder may not have been created yet.

        foreach (var file in files)
        {
            if (Path.GetFileName(file).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            var item = scan.TryRead(StartupSource.StartupFolder, () => ReadStartupFile(file, scope, admin));
            if (item is not null && (includeMicrosoft || !StartupPilotLogic.LooksLikeMicrosoft(item.CommandLine, item.Name)))
                yield return item;
        }
    }

    private static StartupItem ReadStartupFile(string file, string scope, bool admin)
    {
        var info = new FileInfo(file);
        var version = $"{info.Length}|{info.LastWriteTimeUtc.Ticks}|{info.CreationTimeUtc.Ticks}";
        var disabled = string.Equals(info.Directory?.Name, "Disabled", StringComparison.OrdinalIgnoreCase);
        var command = info.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
            ? ResolveShortcut(file) : $"\"{file}\"";
        return new StartupItem
        {
            Source = StartupSource.StartupFolder,
            Scope = scope,
            Name = Path.GetFileNameWithoutExtension(file),
            CommandLine = command,
            SourceVersion = version,
            TargetPath = ExtractExecutablePath(command),
            Enabled = !disabled && ReadStartupApprovedState(
                admin ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, "StartupFolder", info.Name),
            Locator = file,
            RequiresAdmin = admin,
        };
    }

    private static string ResolveShortcut(string lnkPath)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("Windows Script Host is unavailable.");
        dynamic shell = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Windows Script Host could not start.");
        dynamic shortcut = shell.CreateShortcut(lnkPath);
        string target = shortcut.TargetPath ?? string.Empty;
        string args = shortcut.Arguments ?? string.Empty;
        return string.IsNullOrEmpty(args) ? target : $"\"{target}\" {args}";
    }

    // ---------- Task Scheduler ----------

    private static IEnumerable<StartupItem> ScanTaskScheduler(StartupScanResult scan, bool includeMicrosoft)
    {
        using var ts = new TaskService();
        // AllTasks walks folders lazily. SafeAdd keeps earlier rows if MoveNext fails.
        foreach (var task in ts.AllTasks)
        {
            StartupItem? item;
            using (task)
                item = scan.TryRead(StartupSource.TaskScheduler, () => BuildTaskItem(task, includeMicrosoft));
            if (item is not null) yield return item;
        }
    }

    private static StartupItem? BuildTaskItem(ScheduledTask t, bool includeMicrosoft)
    {
        // Only login or boot triggers count as "startup".
        bool relevant = false;
        foreach (var tr in t.Definition.Triggers)
        {
            if (tr.TriggerType == TaskTriggerType.Logon || tr.TriggerType == TaskTriggerType.Boot)
            { relevant = true; break; }
        }
        if (!relevant) return null;

        var path = t.Path;
        if (!includeMicrosoft && (path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)
                                  || path.Equals(@"\MicrosoftEdgeUpdate", StringComparison.OrdinalIgnoreCase)))
            return null;

        var actions = t.Definition.Actions;
        var action = actions.Count > 0 ? actions[0] : null;
        var actionStr = action?.ToString() ?? string.Empty;
        string exe = string.Empty;
        if (action is ExecAction exec)
        {
            exe = exec.Path ?? string.Empty;
            actionStr = string.IsNullOrEmpty(exec.Arguments) ? exe : $"\"{exe}\" {exec.Arguments}";
        }

        return new StartupItem
        {
            Source = StartupSource.TaskScheduler,
            Scope = "Scheduled Task",
            Name = t.Name,
            Description = t.Definition.RegistrationInfo.Description ?? string.Empty,
            Publisher = t.Definition.RegistrationInfo.Author ?? string.Empty,
            CommandLine = actionStr,
            // The grid shows the first action, but enabling the task runs all of them.
            SourceVersion = string.Join("\0", actions.Select(a => a.ToString())),
            TargetPath = ExtractExecutablePath(exe.Length > 0 ? $"\"{exe}\"" : actionStr),
            Enabled = t.Enabled,
            Locator = path,
            RequiresAdmin = true, // disabling/enabling a task that's not yours generally needs elevation
        };
    }

    // ---------- Services ----------

    private static IEnumerable<StartupItem> ScanServices(StartupScanResult scan, bool includeMicrosoft)
    {
        foreach (var service in ServiceController.GetServices())
        {
            StartupItem? item;
            using (service)
                item = scan.TryRead(StartupSource.Service, () => ReadService(service, includeMicrosoft));
            if (item is not null) yield return item;
        }
    }

    private static StartupItem? ReadService(ServiceController service, bool includeMicrosoft)
    {
        var name = service.ServiceName;
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}", writable: false);
        if (key?.GetValue("Start") is not int start)
            throw new IOException($"Could not read startup type for '{name}'.");
        if (start is 0 or 1) return null; // boot and system drivers
        var mode = StartupPilotLogic.ServiceStartupTypeFromStartValue(start);
        if (mode == ServiceStartupType.Unknown)
            throw new IOException($"Unrecognized startup type for '{name}'.");

        var path = Environment.ExpandEnvironmentVariables(key.GetValue("ImagePath") as string ?? string.Empty);
        var display = string.IsNullOrWhiteSpace(service.DisplayName) ? name : service.DisplayName;
        if (!includeMicrosoft && StartupPilotLogic.LooksLikeMicrosoft(path, display)) return null;
        var description = key.GetValue("Description") as string ?? string.Empty;
        return new StartupItem
        {
            Source = StartupSource.Service,
            Scope = "Service",
            Name = display,
            Description = description.StartsWith('@') ? string.Empty : description,
            CommandLine = path,
            TargetPath = ExtractExecutablePath(path),
            Enabled = mode == ServiceStartupType.Automatic,
            ServiceStartupType = mode,
            Locator = name,
            RequiresAdmin = true,
        };
    }

    // Read just the selected entry using the same interpretation as a full scan. Do not
    // suppress errors or apply the Microsoft filter when checking a proposed change.
    internal static StartupItem? ReadCurrent(StartupItem item, string locator)
    {
        switch (item.Source)
        {
            case StartupSource.Registry:
                if (!StartupPilotLogic.TryParseRegistryLocator(locator, out var hive, out var path, out var name))
                    return null;
                using (var root = OpenBase(hive))
                using (var key = root.OpenSubKey(path, writable: false))
                    return key is null ? null : ReadRegistryItem(key, hive, path, item.Scope, name);
            case StartupSource.StartupFolder:
                return ReadStartupFile(locator, item.Scope, item.RequiresAdmin);
            case StartupSource.TaskScheduler:
                using (var ts = new TaskService())
                using (var task = ts.GetTask(locator))
                    return task is null ? null : BuildTaskItem(task, includeMicrosoft: true);
            case StartupSource.Service:
                using (var service = new ServiceController(locator))
                    return ReadService(service, includeMicrosoft: true);
            default:
                return null;
        }
    }

    // ---------- Decoration ----------

    private void Decorate(StartupItem item)
    {
        try
        {
            var path = item.TargetPath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                var fi = new FileInfo(path);
                item.Impact = StartupPilotLogic.ImpactFromFileSize(fi.Length);
                item.Icon = _icons.GetIcon(path);
                try
                {
                    var info = FileVersionInfo.GetVersionInfo(path);
                    if (string.IsNullOrEmpty(item.Publisher) && !string.IsNullOrWhiteSpace(info.CompanyName))
                        item.Publisher = info.CompanyName!;
                    if (string.IsNullOrEmpty(item.Description) && !string.IsNullOrWhiteSpace(info.FileDescription))
                        item.Description = info.FileDescription!;
                }
                catch { }
                item.IsOrphaned = false;
            }
            else
            {
                item.Impact = StartupImpact.Unknown;
                item.IsOrphaned = !string.IsNullOrWhiteSpace(item.TargetPath) || !string.IsNullOrWhiteSpace(item.CommandLine);
            }
        }
        catch (Exception ex) { _log.Warn($"Decorate '{item.Name}': {ex.Message}"); }
    }

    // ---------- helpers ----------

    private static bool ReadStartupApprovedState(RegistryHive hive, string approvedSubkey, string valueName)
    {
        using var baseKey = OpenBase(hive);
        using var key = baseKey.OpenSubKey($@"{StartupPilotLogic.StartupApprovedRoot}\{approvedSubkey}", writable: false);
        var value = key?.GetValue(valueName);
        if (value is null) return true;
        return StartupPilotLogic.ParseStartupApprovedBlob(value as byte[])
            ?? throw new IOException($"Unrecognized startup approval for '{valueName}'.");
    }

    private static readonly Lazy<IReadOnlyList<string>> SearchDirs = new(() =>
    {
        var dirs = new List<string>();
        void Add(string? d) { if (!string.IsNullOrWhiteSpace(d) && !dirs.Contains(d, StringComparer.OrdinalIgnoreCase)) dirs.Add(d); }
        try
        {
            Add(Environment.GetFolderPath(Environment.SpecialFolder.System));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86));
            foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
                Add(p.Trim().Trim('"'));
        }
        catch { }
        return dirs;
    });

    public static string ExtractExecutablePath(string command) =>
        StartupPilotLogic.ExtractExecutablePath(command, File.Exists, SearchDirs.Value);
}
