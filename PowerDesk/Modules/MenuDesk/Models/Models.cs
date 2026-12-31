using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PowerDesk.Modules.MenuDesk.Models;

/// <summary>What is right-clicked when an entry appears.</summary>
[Flags]
public enum MenuPlaces
{
    None       = 0,
    Files      = 1,
    Folders    = 2,
    Background = 4,
    Desktop    = 8,
    Drives     = 16,
    FileTypes  = 32,
}

public enum MenuEntryKind { Command, Extension, App }
public enum MenuStateFilter { All, On, Off }

/// <summary>The kinds of per-user registry value that hide an entry.</summary>
public enum MenuSwitchKind
{
    /// <summary>A flag on one command. Explorer reads it each time it builds a menu.</summary>
    Command,
    /// <summary>A value that covers one machine-wide registration of a shell extension. Also read each time.</summary>
    Handler,
    /// <summary>Explorer's block list. It covers every place that uses the component and is read once, when Explorer starts.</summary>
    Component,
}

/// <summary>One per-user registry value that hides an entry. Registry names ignore case, so equality does too.</summary>
public sealed record MenuSwitch(MenuSwitchKind Kind, string Class, string Key)
{
    /// <summary>
    /// In history, what undo puts back after PowerDesk turned the entry on, when PowerDesk's usual mark is not enough:
    /// the name of another tool's flag on a command, or else the text of the value. Two switches are equal without it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Original { get; init; }

    public bool Equals(MenuSwitch? other) =>
        other is not null && Kind == other.Kind &&
        string.Equals(Class, other.Class, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Key, other.Key, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(Kind,
        StringComparer.OrdinalIgnoreCase.GetHashCode(Class), StringComparer.OrdinalIgnoreCase.GetHashCode(Key));
}

/// <summary>One registration of an entry, such as a command under the Directory class.</summary>
public sealed class MenuLocation
{
    /// <summary>File types this registration covers. Empty for files, folders, drives and the desktop.</summary>
    public IReadOnlyList<string> FileTypes { get; init; } = [];
    public string RegistryPath { get; init; } = string.Empty;

    /// <summary>The value that hides this registration, or null when a per-user value cannot.</summary>
    public MenuSwitch? Switch { get; init; }
    public string? LockReason { get; init; }

    /// <summary>The command or component seen by the scan. A change is refused when Windows reports another one.</summary>
    internal string Target { get; init; } = string.Empty;

    /// <summary>The key of this registration under Software\Classes. Empty for an app package and for a block that outlived its extension.</summary>
    internal string KeyPath { get; init; } = string.Empty;
    /// <summary>The machine's classes hold this registration, so deleting it affects every user and needs administrator access.</summary>
    internal bool ForEveryone { get; init; }

    public bool ShiftOnly { get; init; }
    public bool IsOn { get; set; }
    public bool IsOurs { get; set; }
}

/// <summary>One line under "Shows on". All file types share a line.</summary>
public sealed class MenuPlacement : ObservableObject
{
    public MenuPlaces Places { get; init; }
    public string Text { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public IReadOnlyList<MenuLocation> Locations { get; init; } = [];

    public bool CanChange => Locations.Any(l => l.Switch is not null);
    public string? LockReason => CanChange ? null : Locations.Select(l => l.LockReason).FirstOrDefault(r => r is not null);
    /// <summary>True while any part that can be changed is on.</summary>
    public bool IsOn => Locations.Any(l => l.IsOn && (l.Switch is not null || !CanChange));

    internal void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>One menu entry as people see it, with every place Windows reads it from.</summary>
public sealed class MenuEntry : ObservableObject
{
    /// <summary>Stable between scans, so the selection survives a rescan.</summary>
    public string Id { get; init; } = string.Empty;
    public MenuEntryKind Kind { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public bool IsWindows { get; init; }

    /// <summary>The program, extension file or app package behind the entry.</summary>
    public string Program { get; init; } = string.Empty;
    public string Command { get; init; } = string.Empty;

    /// <summary>The Windows search condition that decides when the entry appears.</summary>
    public string Condition { get; init; } = string.Empty;
    /// <summary>Nothing is left to run. An entry that might still work does not count as missing.</summary>
    public bool IsMissing { get; init; }
    /// <summary>The file that a missing entry names, or empty when Windows knows no file for it.</summary>
    public string MissingFile { get; init; } = string.Empty;
    /// <summary>The drive of the file, such as "E:", when that drive is not there now. The entry may work again later, so it is not missing.</summary>
    public string? MissingDrive { get; init; }
    /// <summary>Why this entry must not be deleted, worded to follow "because", or null when it can be.</summary>
    public string? KeepReason { get; init; }
    public BitmapSource? Icon { get; init; }
    public IReadOnlyList<MenuPlacement> Placements { get; init; } = [];

    public IEnumerable<MenuLocation> Locations => Placements.SelectMany(p => p.Locations);
    internal IEnumerable<MenuLocation> Changeable => Locations.Where(l => l.Switch is not null);

    public MenuPlaces Places => Placements.Aggregate(MenuPlaces.None, (all, p) => all | p.Places);
    public string PlacesLabel => string.Join(", ", Placements.Select(p => p.Text));
    public string PlacesDetail => string.Join(Environment.NewLine, Placements.Select(p => p.Detail));
    public string RegistryPaths => string.Join(Environment.NewLine,
        Locations.Select(l => l.RegistryPath).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));

    public bool CanChange => Changeable.Any();
    /// <summary>The position of the switch. A place that cannot be changed may still differ, which makes the entry partly on.</summary>
    public bool IsOn => (CanChange ? Changeable : Locations).Any(l => l.IsOn);
    public bool IsPartlyOn => Locations.Any(l => l.IsOn) && Locations.Any(l => !l.IsOn);
    public bool IsOurs => Locations.Any(l => l.IsOurs);
    public bool ForEveryone => Locations.Any(l => l.ForEveryone);
    public bool ShiftOnly => Placements.Count > 0 && Locations.All(l => l.ShiftOnly);

    /// <summary>One value covers every place, so places cannot be switched one by one and Explorer must restart.</summary>
    public bool UsesBlockList => Changeable.Any(l => l.Switch!.Kind == MenuSwitchKind.Component);
    public bool HasPlaceSwitches => !UsesBlockList && Placements.Count(p => p.CanChange) > 1;
    public string? LockReason => CanChange ? null : Placements.Select(p => p.LockReason).FirstOrDefault(r => r is not null);

    public string StatusLabel => !CanChange ? (IsOn ? "Always on" : "Off for all users")
        : IsPartlyOn ? "Partly on"
        : IsOn ? "On" : "Off";

    public string KindLabel => Kind switch
    {
        MenuEntryKind.Extension => "Extension",
        MenuEntryKind.App       => "App package",
        _                       => "Command",
    };
    public string Origin => Publisher.Length > 0 ? $"{KindLabel} from {Publisher}" : KindLabel;

    /// <summary>The label at the end of a row. The list shows one, and Details explains every one that applies.</summary>
    public string Flag => IsMissing ? "Missing" : MissingDrive is not null ? "No drive" : ShiftOnly ? "Shift" : string.Empty;
    public string? FlagNote => MissingNote ?? ShiftNote;
    public string? MissingNote =>
        MissingDrive is not null ? $"The file behind this entry is on drive {MissingDrive}, which is not available right now."
        : !IsMissing ? null
        : MissingFile.Length > 0 ? "The file behind this entry could not be found." : "What this entry runs is no longer installed.";
    public string? ShiftNote => ShiftOnly ? "Appears only when you hold Shift as you right-click." : null;

    internal void Refresh()
    {
        foreach (var placement in Placements) placement.Refresh();
        OnPropertyChanged(string.Empty);
    }

    public override string ToString() => Name; // Screen readers announce rows with this.
}

/// <summary>A registry value as Windows stores it. The raw data lets undo put back every kind of value unchanged.</summary>
public sealed record MenuValueCopy(string Name, int Kind, byte[] Data);

/// <summary>A key with its values. The path is empty for the copied key itself and relative to it for the keys below.</summary>
public sealed record MenuSubkeyCopy(string Path, List<MenuValueCopy> Values);

/// <summary>One registration with everything under its key. History keeps it, so that a deleted entry can be put back.</summary>
public sealed record MenuKeyCopy(bool ForEveryone, string Path, List<MenuSubkeyCopy> Keys)
{
    /// <summary>For a key of the user's: the machine's classes had one of the same name when this copy was made.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HadShared { get; init; }

    /// <summary>True when nothing exists there that this copy does not hold as well.</summary>
    internal bool Covers(MenuKeyCopy other) => Contents().IsSupersetOf(other.Contents());
    internal bool Matches(MenuKeyCopy? other) => other is not null && Contents().SetEquals(other.Contents());
    /// <summary>This copy without the keys that the other one does not have.</summary>
    internal MenuKeyCopy Within(MenuKeyCopy other) =>
        this with { Keys = Keys.IntersectBy(other.Keys.Select(k => k.Path), k => k.Path, StringComparer.OrdinalIgnoreCase).ToList() };

    private HashSet<string> Contents() => Keys.SelectMany(key => key.Values
        .Select(v => $"{key.Path}\n{v.Name}\n{v.Kind}\n{Convert.ToHexString(v.Data)}").Append(key.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
}

public sealed class MenuHistoryEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string EntryName { get; set; } = string.Empty;
    public bool TurnedOn { get; set; }
    /// <summary>The values this change wrote or removed.</summary>
    public List<MenuSwitch> Switches { get; set; } = [];
    /// <summary>True when the entry was deleted, or put back by undo, instead of turned on or off.</summary>
    public bool IsDeletion { get; set; }
    /// <summary>What a deletion removed.</summary>
    public List<MenuKeyCopy> Keys { get; set; } = [];
    public bool IsUndo { get; set; }
    public bool Undone { get; set; }

    [JsonIgnore] public string Change => IsDeletion ? (IsUndo ? "Put back" : "Deleted") : (IsUndo ? "Undo · " : "") + (TurnedOn ? "On" : "Off");
    [JsonIgnore] public string TimestampDisplay => Timestamp.ToString("yyyy-MM-dd HH:mm");

    public override string ToString() => $"{EntryName}, {Change}";
}

public sealed class MenuDeskSettings
{
    public bool ShowWindowsEntries { get; set; }
    public bool AllowDeletingWorking { get; set; }
    public List<MenuHistoryEntry> History { get; set; } = [];

    /// <summary>Components Explorer has not picked up yet, with the state it still uses.</summary>
    public Dictionary<string, bool> AwaitingRestart { get; set; } = [];
    public DateTime? AwaitingRestartSince { get; set; }
}
