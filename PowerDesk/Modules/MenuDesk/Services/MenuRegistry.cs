using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PowerDesk.Modules.MenuDesk.Models;

namespace PowerDesk.Modules.MenuDesk.Services;

/// <summary>A command under a class's shell key, with the user's values merged over the machine's as Windows does.</summary>
internal sealed record MenuCommand
{
    /// <summary>False when all that remains is a value that hid a command since removed.</summary>
    public bool IsRegistered { get; init; }
    /// <summary>The command comes from the user's classes. One in the machine's classes under the same name either is not there or runs something else.</summary>
    public bool PerUser { get; init; }
    public string? Text { get; init; }
    public string? Icon { get; init; }
    public string? CommandLine { get; init; }
    /// <summary>The component that runs the command when it has no command line.</summary>
    public string? Component { get; init; }
    /// <summary>Another component receives the file as if it were dropped. Windows prefers it over the command line.</summary>
    public bool HasDropTarget { get; init; }
    /// <summary>It opens a submenu, whatever else its key holds.</summary>
    public bool IsSubmenu { get; init; }
    /// <summary>Windows Installer can fetch the program when this is used.</summary>
    public bool InstallsOnDemand { get; init; }
    /// <summary>Windows added it for an app package and keeps it up to date.</summary>
    public bool InPackage { get; init; }
    public string? Condition { get; init; }
    public bool ShiftOnly { get; init; }

    /// <summary>The user's flag that hides this command, if there is one.</summary>
    public string? UserFlag { get; init; }
    public bool HiddenForUser => UserFlag is not null;
    public bool HiddenForAll { get; init; }
    /// <summary>The app or Windows itself registered this command so that menus never show it.</summary>
    public bool HiddenByDesign { get; init; }
    public bool IsOurs { get; init; }

    public bool IsOn => !HiddenForUser && !HiddenForAll && !HiddenByDesign;
    /// <summary>A plain right-click shows it, without holding Shift.</summary>
    public bool IsShown => IsOn && !ShiftOnly;
    internal string Target => IsRegistered ? $"{Text}\n{CommandLine ?? Component}" : string.Empty;
}

/// <summary>A shell extension under a class's ContextMenuHandlers key.</summary>
internal sealed record MenuHandler
{
    /// <summary>The component Windows uses here once nothing hides it. Null when only PowerDesk's value remains.</summary>
    public string? Clsid { get; init; }
    /// <summary>The key itself is named after the component, so its value has no say.</summary>
    public bool KeyedByClsid { get; init; }
    public bool PerUser { get; init; }
    /// <summary>The machine's classes register the same component here, whether or not the user's do too.</summary>
    public bool ForEveryone { get; init; }
    /// <summary>The user value that covers the machine-wide registration, if there is one.</summary>
    public string? Cover { get; init; }
    public bool Covered => Cover is not null;
    public bool IsOurs => Cover == MenuDeskLogic.Marker;
}

/// <summary>What Windows knows about a component ID.</summary>
internal sealed record MenuComponent
{
    public string? Name { get; init; }
    /// <summary>The library that Explorer loads.</summary>
    public string? Library { get; init; }
    public string? CodeBase { get; init; }
    /// <summary>The command line of a component that runs as a program of its own.</summary>
    public string? Program { get; init; }
    /// <summary>False only when Windows holds nothing at all under this ID.</summary>
    public bool IsRegistered { get; init; }
    public bool ForEveryone { get; init; }
    public bool InstallsOnDemand { get; init; }
    public bool InPackage { get; init; }
}

/// <summary>
/// The registry behind Explorer's right-click menu. Windows lays the user's classes over the machine's, value by value,
/// so one value under HKEY_CURRENT_USER hides a machine-wide entry without touching its registration.
/// Turning entries on and off only writes there. Deleting an entry can also remove its key from the machine's classes.
/// </summary>
internal sealed partial class MenuRegistry(RegistryKey user, RegistryKey machine) : IDisposable
{
    private const string Classes = @"Software\Classes";
    private const string Extensions = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions";
    private const string BlockList = Extensions + @"\Blocked";

    // Windows documents the first flag for hiding a command that programs can still run. The second is its older form.
    private const string HideFlag = "ProgrammaticAccessOnly";
    private const string OldHideFlag = "LegacyDisable";
    private const string FeatureFlag = "HideBasedOnVelocityId";

    private const RegistryValueOptions Raw = RegistryValueOptions.DoNotExpandEnvironmentNames;

    public static MenuRegistry Open() => new(
        RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default),
        RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64));

    public void Dispose()
    {
        user.Dispose();
        machine.Dispose();
    }

    // ---------------------------------------------------------------- Reading

    /// <summary>Subkeys of a class path from both hives.</summary>
    public IReadOnlyList<string> Names(string path = "")
    {
        using var mine = OpenClass(user, path);
        using var shared = OpenClass(machine, path);
        return (mine?.GetSubKeyNames() ?? []).Union(shared?.GetSubKeyNames() ?? [], StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public MenuCommand? ReadCommand(string cls, string verb)
    {
        var path = CommandPath(cls, verb);
        using var mine = OpenClass(user, path);
        using var shared = OpenClass(machine, path);
        if (mine is null && shared is null) return null;

        var userNames = mine?.GetValueNames() ?? [];
        bool UserHas(string name) => userNames.Contains(name, StringComparer.OrdinalIgnoreCase);
        var ownContent = mine is not null && (mine.SubKeyCount > 0 ||
            userNames.Any(n => !n.Equals(HideFlag, StringComparison.OrdinalIgnoreCase) && !n.Equals(OldHideFlag, StringComparison.OrdinalIgnoreCase)));

        bool Either(string name) => UserHas(name) || Has(shared, name);
        string? Value(string name) => (mine?.GetValue(name, null, Raw) ?? shared?.GetValue(name, null, Raw)) as string;
        var line = Text($@"{path}\command", "");
        var component = Value("ExplorerCommandHandler") ?? Text($@"{path}\command", "DelegateExecute");
        using var sharedCommand = shared?.OpenSubKey("command");
        var replaced = shared is not null &&
            !(IsSame(line, sharedCommand?.GetValue("", null, Raw)) &&
              IsSame(component, shared.GetValue("ExplorerCommandHandler", null, Raw) ?? sharedCommand?.GetValue("DelegateExecute", null, Raw)));
        return new()
        {
            IsRegistered = shared is not null || ownContent,
            PerUser = shared is null || replaced,
            Text = Value("MUIVerb") is { Length: > 0 } text ? text : Value(""),
            Icon = Value("Icon"),
            CommandLine = line,
            Component = component,
            HasDropTarget = Text($@"{path}\DropTarget", "Clsid") is not null,
            IsSubmenu = Either("SubCommands") || Either("ExtendedSubCommandsKey"),
            InstallsOnDemand = HasInstaller($@"{path}\command"),
            InPackage = Either("PackageId"),
            Condition = Value("AppliesTo"),
            ShiftOnly = Either("Extended"),
            UserFlag = UserHas(HideFlag) ? HideFlag : UserHas(OldHideFlag) ? OldHideFlag : null,
            HiddenForAll = Has(shared, OldHideFlag),
            HiddenByDesign = Has(shared, HideFlag) || Has(shared, FeatureFlag),
            IsOurs = mine?.GetValue(HideFlag) is MenuDeskLogic.Marker,
        };

        static bool IsSame(string? merged, object? own) => string.Equals(merged, own as string, StringComparison.OrdinalIgnoreCase);
    }

    public MenuHandler? ReadHandler(string cls, string key)
    {
        using var mine = OpenClass(user, HandlerPath(cls, key));
        using var shared = OpenClass(machine, HandlerPath(cls, key));
        if (mine is null && shared is null) return null;
        if (MenuDeskLogic.HandlerId(key) is { } named)
            return new() { Clsid = named, KeyedByClsid = true, PerUser = shared is null, ForEveryone = shared is not null };

        var userText = mine?.GetValue("") as string;
        var registered = MenuDeskLogic.HandlerId(shared?.GetValue("") as string);
        if (MenuDeskLogic.HandlerId(userText) is { } own) return new() { Clsid = own, PerUser = true, ForEveryone = own == registered };

        if (registered is null && userText != MenuDeskLogic.Marker) return null; // Explorer cannot load it from here.
        return new() { Clsid = registered, Cover = userText, ForEveryone = registered is not null };
    }

    /// <summary>Component IDs on the block list with their data. IDs are upper case.</summary>
    public IReadOnlyDictionary<string, string> BlockedForUser() => ReadBlockList(user);
    public IReadOnlyDictionary<string, string> BlockedForAll() => ReadBlockList(machine);

    /// <param name="for32Bit">Reads what 32-bit programs see. They share the menu entries but have component IDs of their own.</param>
    public MenuComponent ReadComponent(string clsid, bool for32Bit = false)
    {
        var path = $@"{(for32Bit ? @"WOW6432Node\" : "")}CLSID\{clsid}";
        var packaged = Exists($@"PackagedCom\ClassIndex\{clsid}");
        using var shared = OpenClass(machine, path);
        return new()
        {
            Name = Text(path, ""), Library = Text($@"{path}\InprocServer32", ""), Program = Text($@"{path}\LocalServer32", ""),
            CodeBase = Text($@"{path}\InprocServer32", "CodeBase"),
            IsRegistered = packaged || Exists(path), ForEveryone = shared is not null, InPackage = packaged,
            InstallsOnDemand = HasInstaller($@"{path}\InprocServer32") || HasInstaller($@"{path}\LocalServer32"),
        };
    }

    /// <summary>Windows Installer leaves its own reference beside the path of a program: a value named after the key it is in.</summary>
    private bool HasInstaller(string path)
    {
        var name = path[(path.LastIndexOf('\\') + 1)..];
        using var mine = OpenClass(user, path);
        using var shared = OpenClass(machine, path);
        return Has(mine, name) || Has(shared, name);
    }

    private bool Exists(string path)
    {
        using var key = OpenClass(user, path) ?? OpenClass(machine, path);
        return key is not null;
    }

    /// <summary>
    /// Windows and installers running as the system own the keys they create. An imported .reg file leaves its importer as owner,
    /// which tells a hand-made command that runs a Windows program apart from one that came with Windows.
    /// </summary>
    public bool IsSystemOwned(string cls, string verb)
    {
        using var shared = OpenClass(machine, CommandPath(cls, verb));
        return shared?.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
            owner.Value is "S-1-5-18" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    }

    /// <summary>Classes that still hold a PowerDesk value, including those whose app is gone.</summary>
    public IEnumerable<string> ChangedClasses()
    {
        using var classes = user.OpenSubKey(Classes);
        // "Open with" can hand a file type to a program directly, whose class is then one level down.
        using var programs = classes?.OpenSubKey("Applications");
        foreach (var name in (classes?.GetSubKeyNames() ?? []).Concat(
            (programs?.GetSubKeyNames() ?? []).Select(program => $@"Applications\{program}")))
        {
            using var commands = classes!.OpenSubKey($@"{name}\shell");
            using var handlers = classes.OpenSubKey($@"{name}\shellex\ContextMenuHandlers");
            if (Holds(commands, HideFlag) || Holds(handlers, "")) yield return name;
        }

        static bool Holds(RegistryKey? parent, string value) => parent?.GetSubKeyNames().Any(name =>
        {
            using var key = parent.OpenSubKey(name);
            return key?.GetValue(value) is MenuDeskLogic.Marker;
        }) == true;
    }

    /// <summary>The current state of one switch, or null when nothing is registered behind it.</summary>
    public MenuSwitchState? Read(MenuSwitch target)
    {
        switch (target.Kind)
        {
            case MenuSwitchKind.Command:
                return ReadCommand(target.Class, target.Key) is { } command && (command.IsRegistered || command.HiddenForUser)
                    ? new(command.IsOn, command.IsOurs,
                        command.HiddenForAll || command.HiddenByDesign || command.IsShown && RunsOnDoubleClick(target.Class, target.Key),
                        command.Target, command.IsOurs ? null : command.UserFlag) : null;
            case MenuSwitchKind.Handler:
                // A component named by the key, or registered by the user's own copy, does not answer to this switch.
                return ReadHandler(target.Class, target.Key) is { } handler
                    ? new(!handler.Covered, handler.IsOurs, handler.KeyedByClsid || handler.PerUser, handler.Clsid ?? string.Empty,
                        handler.IsOurs ? null : handler.Cover) : null;
            default:
                var id = target.Key.ToUpperInvariant();
                var forAll = BlockedForAll().ContainsKey(id);
                var forUser = BlockedForUser().TryGetValue(id, out var data);
                return new(!forUser && !forAll, forUser && IsOurs(data!), forAll, string.Empty, data);
        }
    }

    /// <summary>The scan leaves this command out, but an app can change what double-click runs while the list is open.</summary>
    private bool RunsOnDoubleClick(string cls, string verb)
    {
        var path = $@"{cls}\shell";
        return verb.Equals(MenuDeskLogic.DoubleClickCommand(cls, Text(path, ""), Names(path).Where(IsShown).ToList()), StringComparison.OrdinalIgnoreCase);

        bool IsShown(string name)
        {
            try { return ReadCommand(cls, name) is { IsShown: true }; }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { return false; } // As in the scan.
        }
    }

    // ---------------------------------------------------------------- Writing

    /// <summary>Hides an entry with PowerDesk's mark, or with the value that undo puts back. Shows it by removing either.</summary>
    public void Write(MenuSwitch target, bool on, string name)
    {
        switch (target.Kind)
        {
            case MenuSwitchKind.Command:
                WriteCommand(CommandPath(target.Class, target.Key), on, target.Original);
                break;
            case MenuSwitchKind.Handler:
                WriteHandler(HandlerPath(target.Class, target.Key), on, target.Original ?? MenuDeskLogic.Marker);
                break;
            case MenuSwitchKind.Component:
                WriteBlockList(target.Key, on, target.Original ?? $"{MenuDeskLogic.Marker}: {name}");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(target));
        }
    }

    private void WriteCommand(string path, bool on, string? original)
    {
        if (!on)
        {
            if (original is null) SetClassValue(path, HideFlag, MenuDeskLogic.Marker);
            else SetClassValue(path, original == OldHideFlag ? OldHideFlag : HideFlag, string.Empty); // Windows ignores the text of a flag.
            return;
        }
        using (var key = user.OpenSubKey($@"{Classes}\{path}", writable: true))
        {
            key?.DeleteValue(HideFlag, throwOnMissingValue: false);
            key?.DeleteValue(OldHideFlag, throwOnMissingValue: false);
        }
        RemoveEmptyKeys(path);
    }

    private void WriteHandler(string path, bool on, string text)
    {
        using (var key = user.OpenSubKey($@"{Classes}\{path}", writable: on))
        {
            // Never replace or delete an app's own registration.
            if (MenuDeskLogic.HandlerId(key?.GetValue("") as string) is not null)
                throw new InvalidOperationException(MenuController.Stale);
            if (on) key?.DeleteValue("", throwOnMissingValue: false);
        }
        if (on) RemoveEmptyKeys(path);
        else SetClassValue(path, "", text);
    }

    private void WriteBlockList(string clsid, bool on, string text)
    {
        if (MenuDeskLogic.HandlerId(clsid) is not { } id) throw new ArgumentException("Not a component ID.", nameof(clsid));
        if (!on)
        {
            using var list = user.CreateSubKey(BlockList, writable: true);
            list.SetValue(id, text, RegistryValueKind.String);
            return;
        }
        using (var list = user.OpenSubKey(BlockList, writable: true)) list?.DeleteValue(id, throwOnMissingValue: false);
        DeleteIfEmpty(user, BlockList);
    }

    private void SetClassValue(string path, string name, string text)
    {
        using var key = user.CreateSubKey($@"{Classes}\{path}", writable: true);
        key.SetValue(name, text, RegistryValueKind.String);
    }

    /// <summary>
    /// Explorer shows an empty command key as an entry named after the key, so a key that only held a PowerDesk value
    /// goes with it. Stops at the first key that holds anything else and never reaches Software\Classes itself.
    /// </summary>
    private void RemoveEmptyKeys(string path)
    {
        while (path.Length > 0 && DeleteIfEmpty(user, $@"{Classes}\{path}"))
            path = path.Contains('\\') ? path[..path.LastIndexOf('\\')] : string.Empty;
    }

    private static bool DeleteIfEmpty(RegistryKey hive, string path)
    {
        using (var key = hive.OpenSubKey(path))
        {
            if (key is null) return true;
            if (key.SubKeyCount > 0 || key.ValueCount > 0) return false;
        }
        hive.DeleteSubKey(path, throwOnMissingSubKey: false);
        return true;
    }

    // ---------------------------------------------------------------- Deleting

    /// <summary>
    /// One registration of an entry with everything under it, or null when it is not there. Any part that cannot be read fails the copy.
    /// </summary>
    public MenuKeyCopy? Copy(bool forEveryone, string path)
    {
        using var root = OpenClass(Hive(forEveryone, path), path);
        if (root is null) return null;
        var copy = new MenuKeyCopy(forEveryone, path, []);
        Add(root, string.Empty);
        return copy;

        void Add(RegistryKey key, string name)
        {
            copy.Keys.Add(new(name, key.GetValueNames().Select(value => ReadRaw(key, value)).ToList()));
            foreach (var child in key.GetSubKeyNames())
            {
                using var below = key.OpenSubKey(child) ?? throw new IOException("Part of this entry cannot be read.");
                Add(below, name.Length == 0 ? child : $@"{name}\{child}");
            }
        }
    }

    /// <summary>Deletes what a copy holds, lowest keys first. A key that was added since then is not deleted, and stops this.</summary>
    public void Delete(MenuKeyCopy copy)
    {
        var hive = Hive(copy.ForEveryone, copy.Path);
        if (copy.ForEveryone) Remember(copy);
        foreach (var path in copy.Keys.Select(key => ClassPath(copy, key)).OrderByDescending(path => path.Length))
            hive.DeleteSubKey(path, throwOnMissingSubKey: false);
        // The machine's classes keep their parent keys, as they do when Windows or an app uninstalls something.
        if (!copy.ForEveryone) RemoveEmptyKeys(copy.Path[..copy.Path.LastIndexOf('\\')]);
    }

    /// <summary>Writes back everything in a copy. For every user, that has to be a copy of something that was deleted here.</summary>
    public void Restore(MenuKeyCopy copy)
    {
        var hive = Hive(copy.ForEveryone, copy.Path);
        if (copy.ForEveryone && !Remembers(copy)) throw new InvalidOperationException(MenuController.Altered);
        foreach (var part in copy.Keys)
        {
            using var key = hive.CreateSubKey(ClassPath(copy, part), writable: true);
            foreach (var value in part.Values) WriteRaw(key, value);
        }
    }

    // Any program of the user's can change the settings file that undo reads its copies from. Only administrators can write here,
    // so a checksum shows that a copy was deleted by PowerDesk and that nothing has changed it since.
    private const string Product = @"Software\PowerDesk";
    private const string Deleted = Product + @"\DeletedMenuEntries";

    private void Remember(MenuKeyCopy copy)
    {
        using var known = machine.CreateSubKey(Deleted, writable: true);
        known.SetValue(Checksum(copy), copy.Path);
    }

    private bool Remembers(MenuKeyCopy copy)
    {
        using var known = machine.OpenSubKey(Deleted);
        return Has(known, Checksum(copy));
    }

    public void Forget(MenuKeyCopy copy)
    {
        if (!copy.ForEveryone) return;
        using (var known = machine.OpenSubKey(Deleted, writable: true)) known?.DeleteValue(Checksum(copy), throwOnMissingValue: false);
        if (DeleteIfEmpty(machine, Deleted)) DeleteIfEmpty(machine, Product);
    }

    /// <summary>Spelled out instead of taken from the whole record, because later versions have to come to the same result.</summary>
    internal static string Checksum(MenuKeyCopy copy) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { copy.Path, Keys = copy.Keys.Select(k => new { k.Path, Values = k.Values.Select(v => new { v.Name, v.Kind, v.Data }) }) })));

    // Copies come back from a settings file, and an incomplete path would reach every command of a class.
    private RegistryKey Hive(bool forEveryone, string path) =>
        IsEntryPath(path) ? forEveryone ? machine : user : throw new ArgumentException("Not the key of one menu entry.", nameof(path));

    private static string ClassPath(MenuKeyCopy copy, MenuSubkeyCopy key) =>
        key.Path.Length == 0 ? $@"{Classes}\{copy.Path}" : $@"{Classes}\{copy.Path}\{key.Path}";

    [GeneratedRegex(@"^([^\\]+\\)+(shell|shellex\\ContextMenuHandlers)\\[^\\]+\z", RegexOptions.IgnoreCase)]
    private static partial Regex EntryPath();

    /// <summary>True for the key of a single command or extension, and for nothing above or below it.</summary>
    public static bool IsEntryPath(string? path) => path is not null && EntryPath().IsMatch(path);

    // ---------------------------------------------------------------- Helpers

    public static string CommandPath(string cls, string verb) => $@"{cls}\shell\{verb}";
    public static string HandlerPath(string cls, string name) => $@"{cls}\shellex\ContextMenuHandlers\{name}";
    public static string DisplayPath(bool perUser, string path) => $@"{(perUser ? "HKCU" : "HKLM")}\{Classes}\{path}";
    public static bool IsOurs(string blockData) => blockData.StartsWith(MenuDeskLogic.Marker, StringComparison.Ordinal);

    private static RegistryKey? OpenClass(RegistryKey hive, string path) =>
        hive.OpenSubKey(path.Length == 0 ? Classes : $@"{Classes}\{path}");

    private static bool Has(RegistryKey? key, string name) =>
        key?.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase) == true;

    /// <summary>A class value, with the user's winning.</summary>
    public string? Text(string path, string name)
    {
        using var mine = OpenClass(user, path);
        if (mine?.GetValue(name, null, Raw) is string text) return text;
        using var shared = OpenClass(machine, path);
        return shared?.GetValue(name, null, Raw) as string;
    }

    private static Dictionary<string, string> ReadBlockList(RegistryKey hive)
    {
        var blocked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var list = hive.OpenSubKey(BlockList);
        foreach (var name in list?.GetValueNames() ?? [])
            if (MenuDeskLogic.HandlerId(name) is { } id) blocked[id] = list!.GetValue(name) as string ?? string.Empty;
        return blocked;
    }

    // ---------------------------------------------------------------- Windows API

    // .NET converts text and has no way to write some kinds of value, so copies go around it.

    private static MenuValueCopy ReadRaw(RegistryKey key, string name)
    {
        var size = 0;
        Check(RegQueryValueEx(key.Handle, name, 0, out _, null, ref size));
        var data = new byte[size];
        Check(RegQueryValueEx(key.Handle, name, 0, out var kind, data, ref size));
        return new(name, kind, data[..size]);
    }

    // Windows adds the missing end to a text value if zeros happen to follow it in memory, so make sure that none do.
    private static void WriteRaw(RegistryKey key, MenuValueCopy value) =>
        Check(RegSetValueEx(key.Handle, value.Name, 0, value.Kind, [.. value.Data, 0xFF, 0xFF], value.Data.Length));

    private static void Check(int result)
    {
        if (result != 0) throw new Win32Exception(result);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW")]
    private static extern int RegQueryValueEx(SafeRegistryHandle key, string name, nint reserved, out int kind, [Out] byte[]? data, ref int size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegSetValueExW")]
    private static extern int RegSetValueEx(SafeRegistryHandle key, string name, int reserved, int kind, byte[] data, int size);
}
