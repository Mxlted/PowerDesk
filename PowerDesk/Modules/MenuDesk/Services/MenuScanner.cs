using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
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
    private const string FromWindows = "it comes with Windows";
    private const string FromPackage = "it belongs to an app package";
    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\";
    private static readonly string UserFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\";

    private readonly HashSet<string> _incomplete = [];
    private readonly Dictionary<string, MenuProgram> _programs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CommandGroup> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Registration> _components = [];

    /// <summary>
    /// Whether what an entry runs is there. Missing entries are offered for deletion, so whatever might still work counts as there.
    /// When there are several ways to run it, the first in this order counts.
    /// </summary>
    private enum Presence { There, DriveAway, Gone }

    private sealed record MenuProgram(string Path, Presence Presence, string Publisher, string Description, string Product, bool IsWindows)
    {
        public static readonly MenuProgram None = new("", Presence.There, "", "", "", false);
        public string? MissingDrive => Presence == Presence.DriveAway ? Path[..2].ToUpperInvariant() : null;
    }

    private sealed record CommandGroup(string Name, MenuCommand Command, MenuProgram Program, bool IsWindows)
    {
        public List<(MenuClass, MenuLocation)> Places { get; } = [];
        public Presence Presence { get; set; } = Presence.Gone;
        public string? KeepReason { get; set; }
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

        var presence = LookForCommand(command);
        // The first command that names a program decides how its path is spelled, and the next scan can start with another one.
        var id = $"command|{verb}|{name}|{program.Path}".ToUpperInvariant();
        if (!_commands.TryGetValue(id, out var group)) _commands.Add(id, group = new(name, command, program, isWindows));
        group.Presence = Best(group.Presence, presence);
        // Other programs run "open" by name, even while menus hide it.
        group.KeepReason ??= isWindows ? FromWindows : command.InPackage ? FromPackage
            : presence != Presence.Gone && verb.Equals("open", StringComparison.OrdinalIgnoreCase) ? "other apps use it to open files" : null;
        var path = MenuRegistry.CommandPath(cls.Name, verb);
        group.Places.Add((cls, new MenuLocation
        {
            FileTypes = cls.FileTypes,
            RegistryPath = MenuRegistry.DisplayPath(command.PerUser, path),
            KeyPath = path,
            ForEveryone = !command.PerUser,
            Switch = locked ? null : new(MenuSwitchKind.Command, cls.Name, verb),
            LockReason = locked ? "Hidden for every user of this PC. PowerDesk only changes settings for your account." : null,
            Target = command.Target,
            ShiftOnly = command.ShiftOnly,
            IsOn = command.IsOn,
            IsOurs = command.IsOurs,
        }));
    }

    private MenuEntry BuildCommand(string id, CommandGroup group)
    {
        var isMissing = group.Presence == Presence.Gone && group.KeepReason is null;
        return new()
        {
            Id = id,
            Kind = MenuEntryKind.Command,
            Name = group.Name,
            Publisher = group.Program.Publisher,
            IsWindows = group.IsWindows,
            Program = group.Program.Path,
            Command = group.Command.CommandLine ?? group.Command.Component ?? string.Empty,
            Condition = group.Command.Condition ?? string.Empty,
            IsMissing = isMissing,
            MissingFile = isMissing ? FileIfGone(group.Program) : string.Empty,
            MissingDrive = group.Presence == Presence.DriveAway ? group.Program.MissingDrive : null,
            KeepReason = group.KeepReason,
            Icon = Icon(MenuDeskLogic.IconFile(group.Command.Icon)) ?? Icon(group.Program.Path),
            Placements = MenuDeskLogic.Placements(group.Places),
        };
    }

    private static string FileIfGone(MenuProgram program) => program.Presence == Presence.Gone ? program.Path : string.Empty;

    /// <summary>The program in the command line, else the component that runs it, else the program its icon comes from.</summary>
    private MenuProgram ProgramFor(MenuCommand command)
    {
        var path = StartupScanner.ExtractExecutablePath(command.CommandLine ?? string.Empty);
        if (path.Contains('%')) path = string.Empty; // "%1" runs the file that was clicked.
        if (path.Length == 0 && MenuDeskLogic.HandlerId(command.Component) is { } clsid) path = FileOf(registry.ReadComponent(clsid));
        return Describe(path.Length > 0 ? path : MenuDeskLogic.IconFile(command.Icon));
    }

    // ---------------------------------------------------------------- Looking for what an entry runs

    private static Presence Best(Presence one, Presence other) => one < other ? one : other;

    private Presence LookForCommand(MenuCommand command)
    {
        if (!command.IsRegistered) return Presence.Gone;
        var line = command.CommandLine ?? string.Empty;
        var component = MenuDeskLogic.HandlerId(command.Component);
        if (command.IsSubmenu || command.HasDropTarget || command.InstallsOnDemand || line.Length == 0 && component is null) return Presence.There;
        return Best(line.Length == 0 ? Presence.Gone : LookForProgram(line, forEveryone: !command.PerUser),
            component is null ? Presence.Gone : LookForComponent(component));
    }

    private Presence LookForProgram(string line, bool forEveryone)
    {
        var path = StartupScanner.ExtractExecutablePath(line);
        var presence = Describe(path).Presence;
        if (presence == Presence.There) return presence;
        // A variable such as %LOCALAPPDATA% leads every user to a folder of their own.
        var isTheirs = forEveryone && path.StartsWith(UserFolder, StringComparison.OrdinalIgnoreCase) && !line.Contains(path, StringComparison.OrdinalIgnoreCase);
        return isTheirs || MenuDeskLogic.OtherPaths(line, path).Any(File.Exists) ? Presence.There : presence;
    }

    private Presence LookForComponent(string clsid)
    {
        try { return Best(Look(for32Bit: false), Look(for32Bit: true)); }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { return Presence.There; } // Not readable is not gone.

        Presence Look(bool for32Bit)
        {
            var component = registry.ReadComponent(clsid, for32Bit);
            if (!component.IsRegistered) return Presence.Gone;
            if (component.InPackage || component.InstallsOnDemand) return Presence.There;
            return LinesOf(component).Select(line =>
                // Windows gives 32-bit programs another folder under the name of System32.
                for32Bit && StartupScanner.ExtractExecutablePath(line).StartsWith(WindowsFolder, StringComparison.OrdinalIgnoreCase)
                    ? Presence.There : LookForProgram(line, component.ForEveryone)).DefaultIfEmpty(Presence.There).Min();
        }
    }

    /// <summary>What a component runs, as command lines: a library that Explorer loads, or a program of its own.</summary>
    private static IEnumerable<string> LinesOf(MenuComponent component)
    {
        if (component.Library is not null) yield return $"\"{MenuDeskLogic.ComponentFile(component.Library, component.CodeBase)}\"";
        if (component.Program is not null) yield return component.Program;
    }

    private static string FileOf(MenuComponent component) => StartupScanner.ExtractExecutablePath(LinesOf(component).FirstOrDefault() ?? string.Empty);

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

        // No menu names the extension any more but PowerDesk's block remains, so list it for removal.
        var seen = groups.Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (clsid, data) in forUser)
        {
            if (!MenuRegistry.IsOurs(data) || seen.Contains(clsid)) continue;
            var inPackage = false;
            Try(RegistrySource, () => inPackage = registry.ReadComponent(clsid).InPackage);
            yield return BuildLeftover(clsid, data, inPackage);
        }
    }

    private MenuEntry BuildLeftover(string clsid, string data, bool inPackage)
    {
        // An app package that could not be read this time still has its component.
        var isMissing = LookForComponent(clsid) == Presence.Gone;
        return new()
        {
            Id = $"component|{clsid}", Kind = inPackage ? MenuEntryKind.App : MenuEntryKind.Extension, Command = clsid,
            IsMissing = isMissing, KeepReason = inPackage ? FromPackage : null,
            Name = data[MenuDeskLogic.Marker.Length..].TrimStart(':', ' ') is { Length: > 0 } name ? name : clsid,
            Placements = [new()
            {
                Text = isMissing ? "No longer installed" : "Unknown",
                Detail = isMissing ? "No longer installed" : "PowerDesk could not find where this entry appears.",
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
            var place = new MenuSwitch(MenuSwitchKind.Handler, r.Class.Name, r.Key);
            if (r.Handler is { Covered: true }) return At(place, on: false, r.Handler.IsOurs, target: clsid);
            if (blockedForAll) return At(null, on: false, reason: "Blocked for every user of this PC. PowerDesk only changes settings for your account.");
            if (builtIn && r.Handler is { KeyedByClsid: true } or { PerUser: true })
                return At(null, on: true, reason: "This is part of Explorer, which has no setting to turn it off for one account.");
            return needsBlockList ? At(new(MenuSwitchKind.Component, "", clsid!), !blocked, ours) : At(place, on: true, target: clsid);

            MenuLocation At(MenuSwitch? changes, bool on, bool isOurs = false, string? target = null, string? reason = null)
            {
                var path = r.Handler is null ? string.Empty : MenuRegistry.HandlerPath(r.Class.Name, r.Key);
                return new()
                {
                    FileTypes = r.Class.FileTypes,
                    RegistryPath = r.Handler is null ? string.Empty : MenuRegistry.DisplayPath(r.Handler.PerUser, path),
                    KeyPath = path, ForEveryone = r.Handler?.ForEveryone == true,
                    Switch = changes, LockReason = reason, Target = target ?? string.Empty, IsOn = on, IsOurs = isOurs,
                };
            }
        }

        var isWindows = isApp ? app!.IsWindows : program.IsWindows && registrations.All(r => r.Handler?.PerUser != true);
        var presence = app is not null ? Presence.There : clsid is null ? Presence.Gone : LookForComponent(clsid);
        return new()
        {
            Id = $"component|{id}",
            Kind = isApp ? MenuEntryKind.App : MenuEntryKind.Extension,
            Name = isApp ? MenuDeskLogic.AppName(clsid!, app!.App, app.Command, commandsPerApp[app.PackageName] > 1)
                : MenuDeskLogic.ComponentName(clsid, sources.Text(component.Name), program.Description, program.Product, registrations[0].Key.Trim()),
            Publisher = isApp ? app!.Publisher : program.Publisher,
            IsWindows = isWindows,
            Program = isApp ? app!.PackageName : program.Path,
            Command = clsid ?? string.Empty,
            IsMissing = presence == Presence.Gone,
            MissingFile = presence == Presence.Gone ? FileIfGone(program) : string.Empty,
            MissingDrive = presence == Presence.DriveAway ? program.MissingDrive : null,
            // The user can add an extension of Windows to more places. That gets it listed, but Windows still needs its own registration.
            KeepReason = isWindows || program.IsWindows && registrations.Any(r => r.Handler?.ForEveryone == true) ? FromWindows
                : app is not null || component.InPackage ? FromPackage : null,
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
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return MenuProgram.None with { Path = path };
            if (!File.Exists(path)) return MenuProgram.None with { Path = path, Presence = MenuDeskLogic.NamesOneFile(path) ? WhyNot(path) : Presence.There };
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var publisher = info.CompanyName?.Trim() ?? string.Empty;
                var product = info.ProductName?.Trim() ?? string.Empty;
                // Parts such as Defender live in Program Files and give Windows as their product.
                var isWindows = publisher.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) &&
                    (path.StartsWith(WindowsFolder, StringComparison.OrdinalIgnoreCase) || product.Contains("Windows®", StringComparison.Ordinal));
                return new(path, Presence.There, publisher, info.FileDescription?.Trim() ?? string.Empty, product, isWindows);
            }
            catch (IOException) { return MenuProgram.None with { Path = path }; }
        }

        // File.Exists also says no when a folder cannot be opened, and when a drive is not ready or not there at all.
        static Presence WhyNot(string path)
        {
            try { File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return !Environment.GetLogicalDrives().Contains(path[..2] + @"\", StringComparer.OrdinalIgnoreCase) ? Presence.DriveAway
                    : IsBehindBrokenLink(path) ? Presence.There : Presence.Gone;
            }
            catch (Exception) { return Presence.There; }
            return Presence.There;
        }

        // The last folder that is there can be a link to one that is not, such as on a drive that is away.
        static bool IsBehindBrokenLink(string path)
        {
            var folder = new DirectoryInfo(path).Parent;
            while (folder is { Exists: false }) folder = folder.Parent;
            try { return folder?.LinkTarget is not null && folder.ResolveLinkTarget(returnFinalTarget: true) is not { Exists: true }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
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
