using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using PowerDesk.Modules.MenuDesk.Models;

namespace PowerDesk.Modules.MenuDesk.Services;

/// <summary>A command under a class's shell key, with the user's values merged over the machine's as Windows does.</summary>
internal sealed record MenuCommand
{
    /// <summary>False when all that remains is a value that hid a command since removed.</summary>
    public bool IsRegistered { get; init; }
    public bool PerUser { get; init; }
    public string? Text { get; init; }
    public string? Icon { get; init; }
    public string? CommandLine { get; init; }
    /// <summary>The component that runs the command when it has no command line.</summary>
    public string? Component { get; init; }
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
    /// <summary>The user value that covers the machine-wide registration, if there is one.</summary>
    public string? Cover { get; init; }
    public bool Covered => Cover is not null;
    public bool IsOurs => Cover == MenuDeskLogic.Marker;
}

/// <summary>What Windows knows about a component ID.</summary>
internal sealed record MenuComponent
{
    public string? Name { get; init; }
    /// <summary>The library Explorer loads, or the command line of a program that runs on its own.</summary>
    public string? Server { get; init; }
    public bool IsProgram { get; init; }
    public string? CodeBase { get; init; }
    public bool IsRegistered { get; init; }
}

/// <summary>
/// The registry behind Explorer's right-click menu. Windows lays the user's classes over the machine's, value by value,
/// so one value under HKEY_CURRENT_USER hides a machine-wide entry without touching its registration.
/// Every write in this class lands under HKEY_CURRENT_USER.
/// </summary>
internal sealed class MenuRegistry(RegistryKey user, RegistryKey machine) : IDisposable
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

        string? Value(string name) => (mine?.GetValue(name, null, Raw) ?? shared?.GetValue(name, null, Raw)) as string;
        return new()
        {
            IsRegistered = shared is not null || ownContent,
            PerUser = shared is null,
            Text = Value("MUIVerb") is { Length: > 0 } text ? text : Value(""),
            Icon = Value("Icon"),
            CommandLine = Text($@"{path}\command", ""),
            Component = Value("ExplorerCommandHandler") ?? Text($@"{path}\command", "DelegateExecute"),
            Condition = Value("AppliesTo"),
            ShiftOnly = UserHas("Extended") || Has(shared, "Extended"),
            UserFlag = UserHas(HideFlag) ? HideFlag : UserHas(OldHideFlag) ? OldHideFlag : null,
            HiddenForAll = Has(shared, OldHideFlag),
            HiddenByDesign = Has(shared, HideFlag) || Has(shared, FeatureFlag),
            IsOurs = mine?.GetValue(HideFlag) is MenuDeskLogic.Marker,
        };
    }

    public MenuHandler? ReadHandler(string cls, string key)
    {
        using var mine = OpenClass(user, HandlerPath(cls, key));
        using var shared = OpenClass(machine, HandlerPath(cls, key));
        if (mine is null && shared is null) return null;
        if (MenuDeskLogic.HandlerId(key) is { } named)
            return new() { Clsid = named, KeyedByClsid = true, PerUser = shared is null };

        var userText = mine?.GetValue("") as string;
        if (MenuDeskLogic.HandlerId(userText) is { } own) return new() { Clsid = own, PerUser = true };

        var registered = MenuDeskLogic.HandlerId(shared?.GetValue("") as string);
        if (registered is null && userText != MenuDeskLogic.Marker) return null; // Explorer cannot load it from here.
        return new() { Clsid = registered, Cover = userText };
    }

    /// <summary>Component IDs on the block list with their data. IDs are upper case.</summary>
    public IReadOnlyDictionary<string, string> BlockedForUser() => ReadBlockList(user);
    public IReadOnlyDictionary<string, string> BlockedForAll() => ReadBlockList(machine);

    public MenuComponent ReadComponent(string clsid)
    {
        var path = $@"CLSID\{clsid}";
        var library = Text($@"{path}\InprocServer32", "");
        var program = library is null ? Text($@"{path}\LocalServer32", "") : null;
        using var package = OpenClass(machine, $@"PackagedCom\ClassIndex\{clsid}") ?? OpenClass(user, $@"PackagedCom\ClassIndex\{clsid}");
        return new()
        {
            Name = Text(path, ""), Server = library ?? program, IsProgram = program is not null,
            CodeBase = Text($@"{path}\InprocServer32", "CodeBase"),
            IsRegistered = library is not null || program is not null || package is not null,
        };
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
        DeleteIfEmpty(BlockList);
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
        while (path.Length > 0 && DeleteIfEmpty($@"{Classes}\{path}"))
            path = path.Contains('\\') ? path[..path.LastIndexOf('\\')] : string.Empty;
    }

    private bool DeleteIfEmpty(string path)
    {
        using (var key = user.OpenSubKey(path))
        {
            if (key is null) return true;
            if (key.SubKeyCount > 0 || key.ValueCount > 0) return false;
        }
        user.DeleteSubKey(path, throwOnMissingSubKey: false);
        return true;
    }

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
}
