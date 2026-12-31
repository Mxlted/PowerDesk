using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using PowerDesk.Core.Logging;
using PowerDesk.Modules.MenuDesk.Models;
using PowerDesk.Modules.StartupPilot.Services;

namespace PowerDesk.Modules.MenuDesk.Services;

internal sealed record MenuScan(IReadOnlyList<MenuEntry> Entries, IReadOnlyList<string> Incomplete);

/// <summary>The outside facts a scan needs, so tests can supply their own.</summary>
internal sealed record MenuScanSources
{
    /// <summary>The class of the app that opens each file type now, with the types it opens.</summary>
    public Func<IReadOnlyDictionary<string, IReadOnlyList<string>>> FileTypes { get; init; } = () => new Dictionary<string, IReadOnlyList<string>>();
    public Func<(IReadOnlyList<PackagedCommand> Commands, bool Complete)> Apps { get; init; } = () => ([], true);
    public Func<string, BitmapSource?> Icon { get; init; } = _ => null;
    /// <summary>Turns "@shell32.dll,-8506" into the text it points to.</summary>
    public Func<string?, string?> Text { get; init; } = text => text;
}

/// <summary>
/// Reads the registry and app packages, then gathers the registrations that people see as one entry.
/// An unreadable source marks the scan incomplete and the rest is still listed.
/// </summary>
internal sealed class MenuScanner(ILogger log, MenuRegistry registry, MenuScanSources sources)
{
    private const string RegistrySource = "the registry";
    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\";

    private readonly HashSet<string> _incomplete = [];
    private readonly Dictionary<string, MenuProgram> _programs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CommandGroup> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Registration> _components = [];

    private sealed record MenuProgram(string Path, bool Exists, string Publisher, string Description, string Product, bool IsWindows)
    {
        public static readonly MenuProgram None = new("", false, "", "", "", false);
        public bool IsMissing => Path.Length > 0 && !Exists;
    }

    private sealed record CommandGroup(string Name, MenuCommand Command, MenuProgram Program, bool IsWindows)
    {
        public List<(MenuClass, MenuLocation)> Places { get; } = [];
    }

    private sealed record Registration(MenuClass Class, string Key, MenuHandler? Handler, PackagedCommand? App)
    {
        public string Id => Handler?.Clsid ?? App?.Clsid ?? $"{Class.Name}|{Key}";
    }

    public MenuScan Scan()
    {
        var types = Task.Run(sources.FileTypes);
        var apps = Task.Run(sources.Apps);

        var classes = new Dictionary<string, MenuClass>(StringComparer.OrdinalIgnoreCase);
        foreach (var cls in MenuDeskLogic.CommonClasses) classes.TryAdd(cls.Name, cls);
        Try(RegistrySource, () =>
        {
            foreach (var type in registry.Names(MenuDeskLogic.FileTypesKey))
            {
                var name = $@"{MenuDeskLogic.FileTypesKey}\{type}";
                classes.TryAdd(name, MenuDeskLogic.TypeClass(name, [MenuDeskLogic.TypeName(type)]));
            }
        });
        Try("file types", () =>
        {
            foreach (var (name, extensions) in types.GetAwaiter().GetResult())
                classes.TryAdd(name, MenuDeskLogic.TypeClass(name, extensions));
        });
        // Values left behind for a file type that another app opens now, or whose app is gone.
        Try(RegistrySource, () =>
        {
            foreach (var name in registry.ChangedClasses()) classes.TryAdd(name, MenuDeskLogic.ClassFor(name));
        });

        foreach (var cls in classes.Values)
        {
            Try(RegistrySource, () => ReadCommands(cls));
            Try(RegistrySource, () => ReadHandlers(cls));
        }
        Try("app packages", () =>
        {
            var (commands, complete) = apps.GetAwaiter().GetResult();
            if (!complete) _incomplete.Add("app packages");
            foreach (var app in commands) _components.Add(new(MenuDeskLogic.ClassFor(app.Type), app.Command, null, app));
        });

        var entries = _commands.Select(pair => BuildCommand(pair.Key, pair.Value)).ToList();
        Try(RegistrySource, () => entries.AddRange(BuildComponents()));
        return new(entries, _incomplete.ToList());
    }

    private void Try(string source, Action read)
    {
        try { read(); }
        catch (Exception ex)
        {
            _incomplete.Add(source);
            log.Warn($"Menu scan ({source}): {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- Commands

    private void ReadCommands(MenuClass cls)
    {
        var path = $@"{cls.Name}\shell";
        var commands = new Dictionary<string, MenuCommand>(StringComparer.OrdinalIgnoreCase);
        foreach (var verb in registry.Names(path))
            Try(RegistrySource, () => { if (registry.ReadCommand(cls.Name, verb) is { } command) commands.Add(verb, command); });
        if (commands.Count == 0) return;

        var doubleClick = MenuDeskLogic.DoubleClickCommand(cls.Name, registry.Text(path, ""),
            commands.Where(c => c.Value.IsShown).Select(c => c.Key).ToList());
        foreach (var (verb, command) in commands)
        {
            // Anything PowerDesk hid stays listed, whatever happened to it since, so that it can be restored.
            if (!command.IsOurs && (command.HiddenByDesign || !command.IsRegistered)) continue;
            // "printto" runs when a file is dropped on a printer. Menus never show it.
            if (verb.Equals("printto", StringComparison.OrdinalIgnoreCase)) continue;
            // Apps call "open" by name, and double-click runs whichever command comes first. Neither is an extra to tidy away.
            if (command.IsOn && (verb.Equals("open", StringComparison.OrdinalIgnoreCase) ||
                verb.Equals(doubleClick, StringComparison.OrdinalIgnoreCase))) continue;
            Try(RegistrySource, () => AddCommand(cls, verb, command));
        }
    }

    private void AddCommand(MenuClass cls, string verb, MenuCommand command)
    {
        var name = MenuDeskLogic.CommandName(sources.Text(command.Text), verb, command.Component is not null);
        var program = ProgramFor(command);
        // Windows programs such as cmd.exe also run commands that people add themselves.
        var isWindows = !command.PerUser && (program.IsWindows || program.Path.Length == 0) && registry.IsSystemOwned(cls.Name, verb);
        var locked = command.HiddenForAll && !command.IsOurs;
        if (isWindows && locked) return; // Windows retired this command.

        var id = $"command|{verb}|{name}|{program.Path}";
        if (!_commands.TryGetValue(id, out var group)) _commands.Add(id, group = new(name, command, program, isWindows));
        group.Places.Add((cls, new MenuLocation
        {
            FileTypes = cls.FileTypes,
            RegistryPath = MenuRegistry.DisplayPath(command.PerUser, MenuRegistry.CommandPath(cls.Name, verb)),
            Switch = locked ? null : new(MenuSwitchKind.Command, cls.Name, verb),
            LockReason = locked ? "Hidden for every user of this PC. PowerDesk only changes settings for your account." : null,
            Target = command.Target,
            ShiftOnly = command.ShiftOnly,
            IsOn = command.IsOn,
            IsOurs = command.IsOurs,
        }));
    }

    private MenuEntry BuildCommand(string id, CommandGroup group) => new()
    {
        Id = id,
        Kind = MenuEntryKind.Command,
        Name = group.Name,
        Publisher = group.Program.Publisher,
        IsWindows = group.IsWindows,
        Program = group.Program.Path,
        Command = group.Command.CommandLine ?? group.Command.Component ?? string.Empty,
        Condition = group.Command.Condition ?? string.Empty,
        IsMissing = !group.Command.IsRegistered || group.Program.IsMissing,
        Icon = Icon(MenuDeskLogic.IconFile(group.Command.Icon)) ?? Icon(group.Program.Path),
        Placements = MenuDeskLogic.Placements(group.Places),
    };

    /// <summary>The program in the command line, else the component that runs it, else the program its icon comes from.</summary>
    private MenuProgram ProgramFor(MenuCommand command)
    {
        var path = StartupScanner.ExtractExecutablePath(command.CommandLine ?? string.Empty);
        if (path.Contains('%')) path = string.Empty; // "%1" runs the file that was clicked.
        if (path.Length == 0 && MenuDeskLogic.HandlerId(command.Component) is { } clsid) path = FileOf(registry.ReadComponent(clsid));
        return Describe(path.Length > 0 ? path : MenuDeskLogic.IconFile(command.Icon));
    }

    // A component that runs as a program is registered as a command line.
    private static string FileOf(MenuComponent component) => component.IsProgram
        ? StartupScanner.ExtractExecutablePath(component.Server ?? string.Empty)
        : MenuDeskLogic.ComponentFile(component.Server, component.CodeBase, Environment.SystemDirectory);

    // ---------------------------------------------------------------- Shell extensions and app packages

    private void ReadHandlers(MenuClass cls)
    {
        foreach (var key in registry.Names($@"{cls.Name}\shellex\ContextMenuHandlers"))
            Try(RegistrySource, () =>
            {
                if (registry.ReadHandler(cls.Name, key) is { } handler) _components.Add(new(cls, key, handler, null));
            });
    }

    private IEnumerable<MenuEntry> BuildComponents()
    {
        var (forUser, forAll) = (registry.BlockedForUser(), registry.BlockedForAll());
        var commandsPerApp = _components.Where(r => r.App is not null).GroupBy(r => r.App!.PackageName)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Id).Distinct().Count());
        var groups = _components.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var group in groups)
        {
            MenuEntry? entry = null;
            Try(RegistrySource, () => entry = BuildComponent(group.Key, group.ToList(), forUser, forAll, commandsPerApp));
            if (entry is not null) yield return entry;
        }

        // The extension is gone but PowerDesk's block remains, so list it for removal.
        var seen = groups.Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (clsid, data) in forUser)
            if (MenuRegistry.IsOurs(data) && !seen.Contains(clsid))
                yield return new()
                {
                    Id = $"component|{clsid}", Kind = MenuEntryKind.Extension, Command = clsid, IsMissing = true,
                    Name = data[MenuDeskLogic.Marker.Length..].TrimStart(':', ' ') is { Length: > 0 } name ? name : clsid,
                    Placements = [new()
                    {
                        Text = "No longer installed", Detail = "No longer installed",
                        Locations = [new() { Switch = new(MenuSwitchKind.Component, "", clsid), IsOurs = true }],
                    }],
                };
    }

    private MenuEntry BuildComponent(string id, List<Registration> registrations, IReadOnlyDictionary<string, string> forUser,
        IReadOnlyDictionary<string, string> forAll, Dictionary<string, int> commandsPerApp)
    {
        var clsid = MenuDeskLogic.HandlerId(id);
        var component = clsid is null ? new() : registry.ReadComponent(clsid);
        var file = FileOf(component);
        var program = Describe(file);
        var app = registrations.Select(r => r.App).FirstOrDefault(a => a is not null);
        var isApp = registrations.All(r => r.App is not null);

        var builtIn = MenuDeskLogic.IsBuiltIntoExplorer(file);
        string? blockData = null;
        var blocked = !builtIn && clsid is not null && forUser.TryGetValue(clsid, out blockData);
        var ours = blocked && MenuRegistry.IsOurs(blockData!);
        var blockedForAll = !builtIn && !ours && clsid is not null && forAll.ContainsKey(clsid);
        // Only a registration made for all users under its own name can be covered place by place.
        var needsBlockList = !builtIn && (blocked ||
            registrations.Any(r => r.App is not null || r.Handler is { KeyedByClsid: true } or { PerUser: true }));

        MenuLocation Locate(Registration r)
        {
            var path = r.Handler is null ? string.Empty
                : MenuRegistry.DisplayPath(r.Handler.PerUser, MenuRegistry.HandlerPath(r.Class.Name, r.Key));
            var place = new MenuSwitch(MenuSwitchKind.Handler, r.Class.Name, r.Key);
            if (r.Handler is { Covered: true })
                return new() { FileTypes = r.Class.FileTypes, RegistryPath = path, Switch = place, Target = clsid ?? "", IsOurs = r.Handler.IsOurs };
            if (blockedForAll)
                return new() { FileTypes = r.Class.FileTypes, RegistryPath = path,
                    LockReason = "Blocked for every user of this PC. PowerDesk only changes settings for your account." };
            if (builtIn && r.Handler is { KeyedByClsid: true } or { PerUser: true })
                return new() { FileTypes = r.Class.FileTypes, RegistryPath = path, IsOn = true,
                    LockReason = "This is part of Explorer, which has no setting to turn it off for one account." };
            return needsBlockList
                ? new() { FileTypes = r.Class.FileTypes, RegistryPath = path, Switch = new(MenuSwitchKind.Component, "", clsid!),
                    IsOn = !blocked, IsOurs = ours }
                : new() { FileTypes = r.Class.FileTypes, RegistryPath = path, Switch = place, Target = clsid!, IsOn = true };
        }

        return new()
        {
            Id = $"component|{id}",
            Kind = isApp ? MenuEntryKind.App : MenuEntryKind.Extension,
            Name = isApp ? MenuDeskLogic.AppName(clsid!, app!.App, app.Command, commandsPerApp[app.PackageName] > 1)
                : MenuDeskLogic.ComponentName(clsid, sources.Text(component.Name), program.Description, program.Product, registrations[0].Key.Trim()),
            Publisher = isApp ? app!.Publisher : program.Publisher,
            IsWindows = isApp ? app!.IsWindows : program.IsWindows && registrations.All(r => r.Handler?.PerUser != true),
            Program = isApp ? app!.PackageName : program.Path,
            Command = clsid ?? string.Empty,
            IsMissing = !isApp && (!component.IsRegistered || program.IsMissing),
            Icon = app is null ? Icon(program.Path) : Logo(app.Logo),
            Placements = MenuDeskLogic.Placements(registrations.Select(r => (r.Class, Locate(r)))),
        };
    }

    // ---------------------------------------------------------------- Programs

    private MenuProgram Describe(string path)
    {
        if (path.Length == 0) return MenuProgram.None;
        if (_programs.TryGetValue(path, out var known)) return known;
        return _programs[path] = Read();

        MenuProgram Read()
        {
            // An offline share would hold up the whole scan.
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return MenuProgram.None with { Path = path, Exists = true };
            if (!File.Exists(path)) return MenuProgram.None with { Path = path };
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var publisher = info.CompanyName?.Trim() ?? string.Empty;
                var product = info.ProductName?.Trim() ?? string.Empty;
                // Parts such as Defender live in Program Files and give Windows as their product.
                var isWindows = publisher.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) &&
                    (path.StartsWith(WindowsFolder, StringComparison.OrdinalIgnoreCase) || product.Contains("Windows®", StringComparison.Ordinal));
                return new(path, true, publisher, info.FileDescription?.Trim() ?? string.Empty, product, isWindows);
            }
            catch (IOException) { return MenuProgram.None with { Path = path, Exists = true }; }
        }
    }

    private BitmapSource? Icon(string path) =>
        path.Length == 0 || path.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(path) ? null : sources.Icon(path);

    private static BitmapSource? Logo(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 32;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception) { return null; } // The logo is decoration.
    }
}
