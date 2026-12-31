using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.MenuDesk.Models;
using PowerDesk.Modules.MenuDesk.Services;

namespace PowerDesk.Modules.MenuDesk.ViewModels;

public sealed partial class MenuDeskViewModel : ObservableObject
{
    private const string AllowDeletingText = "Allow deleting entries that still work";

    private readonly ILogger _log;
    private readonly JsonStorageService _storage;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly PermissionService _permissions;
    private readonly IConfirmationService _confirm;
    private readonly IMenuSystem _system;
    private readonly MenuController _controller;
    private readonly string _settingsPath;
    private MenuDeskSettings _settings = new();
    /// <summary>The change or restart that is running now, or the last one.</summary>
    private Task _work = Task.CompletedTask;
    /// <summary>A deletion that is not done yet. Every save includes it, so that not even a crash loses the copy.</summary>
    private MenuHistoryEntry? _deleting;
    private bool _initializing;
    private bool _settingsLoaded;
    private bool _rescanRequested;
    private bool _stopped;

    public ObservableCollection<MenuEntry> Entries { get; } = new();
    public ObservableCollection<MenuHistoryEntry> History { get; } = new();
    public ICollectionView EntriesView { get; }
    public ICollectionView HistoryView { get; }

    [ObservableProperty] private string _searchText = string.Empty;
    /// <summary>None shows every place.</summary>
    [ObservableProperty] private MenuPlaces _placeFilter = MenuPlaces.None;
    [ObservableProperty] private MenuStateFilter _stateFilter = MenuStateFilter.All;
    [ObservableProperty] private bool _showWindowsEntries;
    /// <summary>Off at first, because turning an entry off hides it just as well. Missing entries do not need it.</summary>
    [ObservableProperty] private bool _allowDeletingWorking;

    [ObservableProperty] private DateTime? _lastScan;
    [ObservableProperty] private string? _scanWarning;
    [ObservableProperty] internal partial string? SettingsWarning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(UndoLastCommand))]
    [NotifyCanExecuteChangedFor(nameof(PutBackCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartExplorerCommand))]
    private bool _isScanning;

    /// <summary>True while a change is being written, or while Explorer restarts.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(UndoLastCommand))]
    [NotifyCanExecuteChangedFor(nameof(PutBackCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartExplorerCommand))]
    private bool _isApplying;

    [ObservableProperty] private MenuEntry? _selectedEntry;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PutBackCommand))]
    private MenuHistoryEntry? _selectedChange;

    /// <summary>Set while Explorer still uses the old state of a component.</summary>
    [ObservableProperty] private string? _restartNotice;

    public bool IsBusy => IsScanning || IsApplying;
    public bool HasScan { get; private set; }

    public int EntryCount   => Entries.Count(IsListed);
    public int OnCount      => Entries.Count(e => IsListed(e) && e.IsOn);
    public int OffCount     => Entries.Count(e => IsListed(e) && !e.IsOn);
    public int ChangedCount => Entries.Count(e => e.IsOurs);

    public MenuDeskViewModel(ILogger log, JsonStorageService storage, StatusService status, RecentActionsService recent,
        IconService icons, PermissionService permissions, IConfirmationService confirm)
        : this(log, storage, status, recent, permissions, confirm, PathService.ModuleSettingsFile("MenuDesk"), new WindowsMenuSystem(log, icons))
    {
    }

    internal MenuDeskViewModel(ILogger log, JsonStorageService storage, StatusService status, RecentActionsService recent,
        PermissionService permissions, IConfirmationService confirm, string settingsPath, IMenuSystem system)
    {
        _log = log;
        _storage = storage;
        _status = status;
        _recent = recent;
        _permissions = permissions;
        _confirm = confirm;
        _settingsPath = settingsPath;
        _system = system;
        _controller = new MenuController(log, system);

        EntriesView = new ListCollectionView(Entries) { Filter = EntryFilter };
        EntriesView.SortDescriptions.Add(new SortDescription(nameof(MenuEntry.Name), ListSortDirection.Ascending));
        EntriesView.SortDescriptions.Add(new SortDescription(nameof(MenuEntry.PlacesLabel), ListSortDirection.Ascending));

        HistoryView = CollectionViewSource.GetDefaultView(History);
        History.CollectionChanged += (_, _) => UndoLastCommand.NotifyCanExecuteChanged();
    }

    public async Task InitializeAsync()
    {
        _initializing = true;
        try
        {
            _settings = await _storage.LoadAsync(_settingsPath, () => new MenuDeskSettings(),
                s => s.History.All(h => h is not null && h.Switches.All(IsUsable) && h.Keys.All(IsUsable)));
            if (_stopped) return;
            ShowWindowsEntries = _settings.ShowWindowsEntries;
            AllowDeletingWorking = _settings.AllowDeletingWorking;
            History.Clear();
            foreach (var change in _settings.History.OrderByDescending(h => h.Timestamp)) History.Add(change);
            _settingsLoaded = true;
        }
        finally { _initializing = false; }

        await UpdateRestartNoticeAsync();
        if (_rescanRequested) await RescanAsync();
    }

    // Undo writes to these places, so a record with a part missing counts as damage.
    private static bool IsUsable(MenuSwitch? target) => target is { Class: not null, Key: not null } && Enum.IsDefined(target.Kind);
    private static bool IsUsable(MenuKeyCopy? copy) => copy is { Keys: not null } && MenuRegistry.IsEntryPath(copy.Path) &&
        copy.Keys.All(k => k is { Path: not null, Values: not null } && k.Values.All(v => v is { Name: not null, Data: not null }));

    /// <summary>
    /// Runs each time the page comes into view. The first visit starts the scan, so people who never open
    /// this tool do not wait for it when PowerDesk starts.
    /// </summary>
    public async Task ShowAsync()
    {
        await UpdateRestartNoticeAsync();
        if (!HasScan) await RescanAsync();
    }

    public async Task ShutdownAsync(bool persist = true)
    {
        _stopped = true;
        _rescanRequested = false;
        // Leaving halfway would drop a change from the history, or leave Windows without a taskbar.
        await Task.WhenAny(_work);
        if (persist) await SaveAsync();
    }

    private async Task<bool> SaveAsync(bool flush = false)
    {
        // Never overwrite the user's history with defaults when the load itself failed.
        if (!_settingsLoaded) return false;
        _settings.ShowWindowsEntries = ShowWindowsEntries;
        _settings.AllowDeletingWorking = AllowDeletingWorking;
        _settings.History = _deleting is null ? [.. History] : [_deleting, .. History];
        if (await _storage.SaveAsync(_settingsPath, _settings, flush))
        {
            SettingsWarning = null;
            return true;
        }
        SettingsWarning = "MenuDesk settings could not be saved.";
        _status.Set(SettingsWarning, StatusKind.Warning);
        return false;
    }

    // ---------------------------------------------------------------- Filters

    partial void OnSearchTextChanged(string value) => EntriesView.Refresh();
    partial void OnPlaceFilterChanged(MenuPlaces value) => EntriesView.Refresh();
    partial void OnStateFilterChanged(MenuStateFilter value) => EntriesView.Refresh();
    partial void OnShowWindowsEntriesChanged(bool value)
    {
        RefreshViews();
        if (!_initializing) _ = SaveAsync();
    }
    partial void OnAllowDeletingWorkingChanged(bool value)
    {
        if (!_initializing) _ = SaveAsync();
    }

    /// <summary>Entries that come with Windows are hidden at first, except those that PowerDesk turned off.</summary>
    private bool IsListed(MenuEntry entry) => ShowWindowsEntries || !entry.IsWindows || entry.IsOurs;

    private bool EntryFilter(object obj)
    {
        if (obj is not MenuEntry entry || !IsListed(entry)) return false;
        if (StateFilter == MenuStateFilter.On && !entry.IsOn) return false;
        if (StateFilter == MenuStateFilter.Off && entry.IsOn) return false;
        if (PlaceFilter != MenuPlaces.None && (entry.Places & PlaceFilter) == 0) return false;
        var query = SearchText.Trim();
        return query.Length == 0 || new[] { entry.Name, entry.Publisher, entry.Program, entry.Command }.Any(Matches)
            || entry.Locations.SelectMany(l => l.FileTypes).Any(Matches);

        bool Matches(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshViews()
    {
        EntriesView.Refresh();
        OnPropertyChanged(nameof(EntryCount));
        OnPropertyChanged(nameof(OnCount));
        OnPropertyChanged(nameof(OffCount));
        OnPropertyChanged(nameof(ChangedCount));
        RestoreAllCommand.NotifyCanExecuteChanged();
    }

    // ---------------------------------------------------------------- Scan

    [RelayCommand]
    public async Task RescanAsync()
    {
        // A request that arrives during a scan or a change is queued, so the list always ends up current.
        if (_stopped) return;
        if (IsBusy || !_settingsLoaded) { _rescanRequested = true; return; }
        IsScanning = true;
        try
        {
            do
            {
                _rescanRequested = false;
                await RunScanOnceAsync();
            } while (_rescanRequested);
        }
        finally { IsScanning = false; }
    }

    private async Task RunScanOnceAsync()
    {
        _status.Set("Scanning right-click menus…", StatusKind.Info);
        try
        {
            var scan = await Task.Run(_system.Scan);
            if (_stopped || _rescanRequested) return; // A newer request superseded this result.

            var selected = SelectedEntry?.Id;
            Entries.Clear();
            foreach (var entry in scan.Entries) Entries.Add(entry);
            SelectedEntry = selected is null ? null : Entries.FirstOrDefault(e => e.Id == selected && EntryFilter(e));
            HasScan = true;
            RefreshViews();

            if (scan.Incomplete.Count == 0)
            {
                ScanWarning = null;
                LastScan = DateTime.Now;
                _status.Set($"Scan complete. {EntryCount} menu {(EntryCount == 1 ? "entry" : "entries")}.", StatusKind.Success);
            }
            else
            {
                ScanWarning = $"Incomplete scan. Could not read all entries from {string.Join(", ", scan.Incomplete)}. Rescan to retry.";
                _status.Set(ScanWarning, StatusKind.Warning);
            }
            await UpdateRestartNoticeAsync();
        }
        catch (Exception ex)
        {
            if (_stopped || _rescanRequested) return;
            _log.Error("Menu scan", ex);
            ScanWarning = HasScan ? "Scan failed. Showing previous results. Rescan to retry."
                                  : "Scan failed. Rescan to retry or check the log in Settings.";
            _status.Set(ScanWarning, StatusKind.Error);
        }
    }

    // ---------------------------------------------------------------- Changes

    private bool TryBeginApply()
    {
        if (IsBusy || !_settingsLoaded)
        {
            _status.Set("Wait for MenuDesk to finish before making a change.", StatusKind.Warning);
            return false;
        }
        IsApplying = true;
        return true;
    }

    private async Task EndApplyAsync()
    {
        IsApplying = false;
        if (!_rescanRequested) return;
        var (message, kind) = (_status.Message, _status.Kind);
        await RescanAsync();
        _status.Set(message, kind); // The outcome of the change matters more. A scan warning stays on the page.
    }

    [RelayCommand]
    public Task ToggleAsync(MenuEntry? entry)
    {
        entry ??= SelectedEntry;
        return entry is null ? Task.CompletedTask : SetAsync([entry], !entry.IsOn);
    }

    public Task TurnOnAsync(IList? selected) => SetAsync(selected?.OfType<MenuEntry>().ToList() ?? [], on: true);
    public Task TurnOffAsync(IList? selected) => SetAsync(selected?.OfType<MenuEntry>().ToList() ?? [], on: false);

    /// <summary>Turns an entry on or off in one place, such as folders, and leaves its other places alone.</summary>
    public async Task TogglePlaceAsync(MenuPlacement? placement)
    {
        if (placement is null || !TryBeginApply()) return;
        try
        {
            if (Entries.FirstOrDefault(e => e.Placements.Contains(placement)) is not { HasPlaceSwitches: true } entry)
            {
                _status.Set("This row is out of date. Select the entry again.", StatusKind.Warning);
                return;
            }
            var on = !placement.IsOn;
            var name = $"{entry.Name} ({placement.Text})";
            await ChangeAsync(RequestsFor(entry, placement.Locations, on), on, name);
        }
        finally { await EndApplyAsync(); }
    }

    private async Task SetAsync(IReadOnlyList<MenuEntry> entries, bool on)
    {
        if (!TryBeginApply()) return;
        try
        {
            if (!AreCurrent(entries)) return;
            if (entries is [{ LockReason: { } reason }]) _status.Set(reason, StatusKind.Warning);
            else await SwitchAsync(entries, on);
        }
        finally { await EndApplyAsync(); }
    }

    private bool AreCurrent(IReadOnlyList<MenuEntry> entries)
    {
        if (entries.Count > 0 && entries.All(Entries.Contains)) return true;
        _status.Set(entries.Count == 0 ? "Select one or more entries first." : "This row is out of date. Select the entry again.",
            StatusKind.Warning);
        return false;
    }

    /// <param name="chosen">The user has just chosen this for these entries, so ask again only if it does more than hide them.</param>
    private async Task SwitchAsync(IReadOnlyList<MenuEntry> entries, bool on, bool chosen = false)
    {
        var pending = entries.Where(e => RequestsFor(e, e.Locations, on).Any()).ToList();
        if (pending.Count == 0)
        {
            _status.Set($"Nothing to turn {(on ? "on" : "off")}.", StatusKind.Info);
            return;
        }
        if (!on && !ConfirmOff(pending, chosen)) return;
        await ChangeAsync(pending.SelectMany(e => RequestsFor(e, e.Locations, on)), on, NameOf(pending));
    }

    private static string NameOf(IEnumerable<MenuEntry> entries) => MenuDeskLogic.Shorten(entries.Select(e => e.Name).ToList(), 2);

    /// <summary>One request per switch that has to change. Places can share a switch.</summary>
    private static IEnumerable<MenuRequest> RequestsFor(MenuEntry entry, IEnumerable<MenuLocation> locations, bool on) =>
        locations.Where(l => l.Switch is not null && l.IsOn != on).DistinctBy(l => l.Switch)
            .Select(l => new MenuRequest(l.Switch!, entry.Name, l.IsOn, l.Target));

    private bool ConfirmOff(IReadOnlyList<MenuEntry> entries, bool chosen)
    {
        // Blocking an app's command only affects its menu entry, but an extension can also supply icons, columns or property pages.
        var blocksExtension = entries.Any(e => e is { Kind: MenuEntryKind.Extension, UsesBlockList: true });
        if (chosen && !blocksExtension) return true;
        if (entries.Count == 1)
            return !blocksExtension || _confirm.Confirm(
                $"Turn off '{entries[0].Name}'?\n\nWindows blocks this extension as a whole for your account, including any icons or property pages it adds. " +
                "The change shows after File Explorer restarts.",
                "Turn off extension", "Turn off");

        var names = Lines(entries, e => e.Name);
        if (blocksExtension) names += "\n\nWindows blocks some of these extensions as a whole for your account, including any icons or property pages they add.";
        return _confirm.Confirm($"Turn off {entries.Count} entries?\n\n{names}", "Turn off entries", "Turn off");
    }

    private static string Lines(IReadOnlyList<MenuEntry> entries, Func<MenuEntry, string> line) =>
        string.Join("\n", entries.Take(8).Select(e => "  • " + line(e))) + (entries.Count > 8 ? $"\n  … and {entries.Count - 8} more" : "");

    private Task ChangeAsync(IEnumerable<MenuRequest> requests, bool on, string name, MenuHistoryEntry? undo = null) =>
        _work = ApplyAsync(requests.ToList(), on, name, undo);

    /// <summary>Makes a change, brings the list in line with what Windows then reports, and records it for undo.</summary>
    private async Task ApplyAsync(List<MenuRequest> requests, bool on, string name, MenuHistoryEntry? undo)
    {
        var change = await Task.Run(() => _controller.Set(requests, on));
        foreach (var entry in Entries)
        {
            var touched = entry.Locations.Where(l => l.Switch is not null && change.States.GetValueOrDefault(l.Switch) is not null).ToList();
            foreach (var location in touched)
            {
                var state = change.States[location.Switch!]!;
                // Read everything again when another tool's value went, which can affect more than this row,
                // or when nothing is installed behind the row, which can leave nothing to list.
                if (state.IsOn && !location.IsOn && (!location.IsOurs || entry.IsMissing)) change.RequiresRescan = true;
                (location.IsOn, location.IsOurs) = (state.IsOn, state.IsOurs);
            }
            if (touched.Count > 0) entry.Refresh();
        }
        // The scan leaves some entries out while they are on, and undo can turn those off again.
        var listed = Entries.SelectMany(e => e.Changeable).Select(l => l.Switch!).ToHashSet();
        if (change.RequiresRescan || !change.Changed.All(listed.Contains)) _rescanRequested = true;
        RefreshViews();

        if (undo is not null && change.Error is null) undo.Undone = true;
        if (change.Changed.Count > 0)
        {
            Record(new() { EntryName = name, TurnedOn = on, Switches = change.Changed, IsUndo = undo is not null });
            TrackRestart(change.Changed, on);
        }
        Report(change, $"{(on ? "Turned on" : "Turned off")}: {name}", $"Nothing left to turn {(on ? "on" : "off")}.");
        if (change.Changed.Count > 0 || undo is not null)
        {
            UndoLastCommand.NotifyCanExecuteChanged();
            await SaveAsync(); // After the report, so that a failure to save is what stays in the status bar.
        }
    }

    private void Record(MenuHistoryEntry change)
    {
        History.Insert(0, change);
        MenuDeskLogic.TrimHistory(History);
    }

    private void Report(MenuChange change, string outcome, string nothing)
    {
        if (!change.IsEmpty) _recent.Add("MenuDesk", change.Error is null ? outcome : $"{outcome} (in part)");

        if (change.Error is { } error)
            _status.Set(change.IsEmpty ? error : $"Only part of this changed. {error}", StatusKind.Warning);
        else if (change.IsEmpty)
            _status.Set(change.KeptNewer ? "Nothing was put back, because the app has added it again itself." : nothing, StatusKind.Info);
        else
        {
            var waits = change.Changed.Any(s => s.Kind == MenuSwitchKind.Component && _settings.AwaitingRestart.ContainsKey(s.Key.ToUpperInvariant()));
            _status.Set($"{outcome}.{(change.KeptNewer ? " The app has added the rest again itself." : "")}{(waits ? " Restart File Explorer to see it." : "")}",
                StatusKind.Success);
        }
    }

    // ---------------------------------------------------------------- Deleting

    /// <summary>Why an entry stays, worded to follow "because", or null when it can be deleted.</summary>
    private string? ReasonToKeep(MenuEntry entry) =>
        entry.KeepReason ?? (entry.IsMissing || AllowDeletingWorking ? null
            : entry.MissingDrive is { } drive ? $"its file may still be on drive {drive}, which is not available right now" : "it still works");

    private static bool CanTurnOff(MenuEntry entry) => entry is { CanChange: true, IsOn: true };

    public Task DeleteAsync(MenuEntry? entry)
    {
        entry ??= SelectedEntry;
        return entry is null ? Task.CompletedTask : DeleteAsync(new[] { entry });
    }

    /// <summary>
    /// Deletes entries after a warning. Missing ones can always go. The others need the option, and the warning suggests turning them off instead.
    /// </summary>
    [RelayCommand]
    public async Task DeleteAsync(IList? selected)
    {
        if (!TryBeginApply()) return;
        var relaunch = false;
        try
        {
            var entries = selected?.OfType<MenuEntry>().ToList() ?? [];
            if (!AreCurrent(entries)) return;
            var allowed = entries.Where(e => ReasonToKeep(e) is null).ToList();
            var ready = allowed.Where(e => !e.ForEveryone || _permissions.IsAdministrator).ToList();
            var (asked, choice) = allowed.Count == 0 ? (entries, AskToTurnOff(entries))
                : ready.Count == 0 ? (allowed, AskToRelaunch(allowed))
                : (ready, AskToDelete(ready, entries.Except(ready).ToList()));

            if (choice == PromptChoice.Alternative) await SwitchAsync(asked, on: false, chosen: true);
            else if (choice == PromptChoice.Action && ready.Count > 0) await (_work = RemoveAsync(ready));
            else relaunch = choice == PromptChoice.Action;
        }
        finally { await EndApplyAsync(); }
        if (relaunch) _permissions.RequestElevation(_status);
    }

    /// <summary>None of these entries can be deleted. Says why, and offers to turn them off.</summary>
    private PromptChoice AskToTurnOff(IReadOnlyList<MenuEntry> entries)
    {
        var (single, them) = (entries.Count == 1, entries.Count == 1 ? "it" : "them");
        var allow = entries.Any(e => e.KeepReason is null)
            ? $"To delete {(single ? "it" : "those that still work")} anyway, first select \"{AllowDeletingText}\" under Bulk." : null;
        var reason = single ? $"PowerDesk does not delete '{entries[0].Name}' because {ReasonToKeep(entries[0])}."
            : "PowerDesk does not delete any of the selected entries.";
        if (!entries.Any(CanTurnOff))
        {
            _status.Set(allow is null ? reason : $"{reason} {allow}", StatusKind.Warning);
            return PromptChoice.Cancel;
        }
        var text = new List<string?>
        {
            single ? reason : $"{reason}\n\n{Lines(entries, e => $"{e.Name}: {ReasonToKeep(e)}")}",
            $"You can turn {them} off instead. That hides {them} from your menus, and you can turn {them} back on at any time.",
            allow,
        };
        return _confirm.Confirm(Paragraphs(text), "Turn off instead?", "Turn off") ? PromptChoice.Alternative : PromptChoice.Cancel;
    }

    /// <summary>Deleting these entries is allowed, but Windows only lets an administrator do it.</summary>
    private PromptChoice AskToRelaunch(IReadOnlyList<MenuEntry> entries)
    {
        var (them, are) = entries.Count == 1 ? ("it", "it is") : ("them", "they are");
        var suggest = entries.Any(CanTurnOff);
        var text = new List<string?>
        {
            entries.Count == 1 ? $"Deleting '{entries[0].Name}' needs administrator access, because {are} registered for every user of this PC."
                : $"Deleting these entries needs administrator access, because {are} registered for every user of this PC:\n\n{Lines(entries, e => e.Name)}",
            suggest ? $"Turning {them} off does not. That hides {them} from your menus, and you can turn {them} back on at any time." : null,
            $"To delete {them}, save your edits in other tools, relaunch as administrator, then choose Delete again.",
        };
        return _confirm.Choose(Paragraphs(text), "Administrator access needed", "Relaunch as administrator", suggest ? "Turn off instead" : null);
    }

    private PromptChoice AskToDelete(IReadOnlyList<MenuEntry> entries, IReadOnlyList<MenuEntry> kept)
    {
        var suggest = entries.Any(e => !e.IsMissing && CanTurnOff(e));
        var text = WarningFor(entries, suggest);
        if (kept.Count > 0) text.Add($"These stay:\n{Lines(kept, e => $"{e.Name}: {ReasonToKeep(e) ?? "it needs administrator access"}")}");
        return _confirm.Choose(Paragraphs(text), entries.Count == 1 ? "Delete entry" : "Delete entries", "Delete",
            suggest ? "Turn off instead" : null, destructive: true);
    }

    /// <summary>What holds for all of the entries comes before the list, which names every one and can be long enough to scroll.</summary>
    private List<string?> WarningFor(IReadOnlyList<MenuEntry> entries, bool suggest)
    {
        var (single, forEveryone) = (entries.Count == 1, entries.All(e => e.ForEveryone));
        return
        [
            $"Delete {(single ? $"'{entries[0].Name}'" : $"{entries.Count} entries")}{(forEveryone ? " for every user of this PC" : "")}?",
            single ? StateOf(entries[0]) : suggest ? "Turning them off instead hides them too, and you can turn them back on at any time." : null,
            entries.All(e => e.IsMissing) ? null : single ? "If you delete it, its app may add it again when it updates."
                : "If you delete them, their apps may add them again when they update.",
            // PowerDesk can only block an extension as a whole, and nothing would show that block once the entry is gone.
            entries.Any(e => e is { Kind: MenuEntryKind.Extension, UsesBlockList: true, IsOurs: true, IsMissing: false })
                ? "Deleting an extension that PowerDesk blocks also unblocks its other parts, such as icons or property pages." : null,
            _permissions.IsAdministrator && entries.Any(e => e.MissingDrive is not null)
                ? "PowerDesk runs as administrator now, which often hides network drives." : null,
            $"PowerDesk keeps a copy, so you can put {(single ? "it" : "them")} back from History.",
            single ? null : string.Join("\n", entries.Select(e => $"  • {e.Name} ({ShortStateOf(e)}{(e.ForEveryone && !forEveryone ? ", deleted for every user" : "")})")),
        ];
    }

    private static string? StateOf(MenuEntry entry)
    {
        if (entry.IsMissing) return entry.MissingFile.Length > 0 ? $"The file behind this entry could not be found:\n{entry.MissingFile}" : entry.MissingNote;
        var state = entry.MissingDrive is null ? "This entry still works." : $"{entry.MissingNote} The entry can work again once the drive is back.";
        return CanTurnOff(entry) ? $"{state} Turning it off hides it too, and you can turn it back on at any time."
            : entry.IsOn ? state : $"{state} It is off already, so your menus do not show it. You can leave it that way.";
    }

    private static string ShortStateOf(MenuEntry entry) =>
        entry.IsMissing ? "missing" : entry.MissingDrive is { } drive ? $"drive {drive} is not available" : "still works";

    private static string Paragraphs(IEnumerable<string?> text) => string.Join("\n\n", text.OfType<string>());

    private async Task RemoveAsync(IReadOnlyList<MenuEntry> entries)
    {
        _status.Set($"Deleting {NameOf(entries)}…", StatusKind.Info);
        var change = new MenuChange();
        var removals = await Task.Run(() => _controller.Prepare(entries, change));
        var record = new MenuHistoryEntry
        {
            EntryName = NameOf(removals.Select(r => r.Entry)), IsDeletion = true,
            Keys = removals.SelectMany(r => r.Keys).ToList(), Switches = removals.SelectMany(r => r.Blocks).ToList(),
        };

        // Nothing is deleted before the copy is on disk.
        _deleting = removals.Count > 0 ? record : null;
        var copied = _deleting is not null && await SaveAsync(flush: true);
        if (copied)
        {
            var deleted = await Task.Run(() => _controller.Delete(removals, change));
            (record.EntryName, record.Keys, record.Switches) = (NameOf(deleted), change.Keys, change.Changed);
            if (!change.IsEmpty) Record(record);
            // No menu is waiting for these any more, whatever Explorer still has.
            foreach (var block in change.Changed) _settings.AwaitingRestart.Remove(block.Key.ToUpperInvariant());
            ShowRestartNotice();
        }
        else if (removals.Count > 0) change.Error = "Could not save a copy for undo, so nothing was deleted.";
        _deleting = null;

        if (change.RequiresRescan) _rescanRequested = true;
        Report(change, $"Deleted: {record.EntryName}", "Nothing left to delete.");
        if (copied) await SaveAsync();
    }

    // ---------------------------------------------------------------- Undo and restore

    private MenuHistoryEntry? LastChange => History.FirstOrDefault(h => !h.IsUndo && !h.Undone);

    private bool CanUndoLast() => !IsBusy && LastChange is not null;

    [RelayCommand(CanExecute = nameof(CanUndoLast))]
    public async Task UndoLastAsync()
    {
        if (LastChange is { IsDeletion: true } deletion)
        {
            await PutBackAsync(deletion);
            return;
        }
        if (!TryBeginApply()) return;
        try
        {
            if (LastChange is not { } last)
            {
                _status.Set("Nothing to undo.", StatusKind.Info);
                return;
            }
            var names = Entries.SelectMany(e => e.Locations.Where(l => l.Switch is not null), (e, l) => (l.Switch, e.Name))
                .DistinctBy(x => x.Switch).ToDictionary(x => x.Switch!, x => x.Name);
            var requests = last.Switches.Select(s => new MenuRequest(s, names.GetValueOrDefault(s, last.EntryName)));
            await ChangeAsync(requests, !last.TurnedOn, last.EntryName, last);
        }
        finally { await EndApplyAsync(); }
    }

    private static bool IsDeleted(MenuHistoryEntry? change) => change is { IsDeletion: true, IsUndo: false, Undone: false };

    private bool CanPutBack() => !IsBusy && IsDeleted(SelectedChange);

    /// <summary>Puts back the deletion that is selected in the history, without undoing what came after it.</summary>
    [RelayCommand(CanExecute = nameof(CanPutBack))]
    public Task PutBackAsync() => IsDeleted(SelectedChange) ? PutBackAsync(SelectedChange!) : Task.CompletedTask;

    private async Task PutBackAsync(MenuHistoryEntry deletion)
    {
        if (!TryBeginApply()) return;
        var relaunch = false;
        try
        {
            if (_permissions.IsAdministrator || !deletion.Keys.Any(k => k.ForEveryone)) await (_work = RestoreAsync(deletion));
            else relaunch = _confirm.Confirm($"Putting back '{deletion.EntryName}' needs administrator access, because " +
                $"{(deletion.Keys.All(k => k.ForEveryone) ? "it" : "part of it")} was deleted for every user of this PC.\n\n" +
                "Save your edits in other tools, relaunch as administrator, then select it in History and choose Put back.",
                "Administrator access needed", "Relaunch as administrator");
        }
        finally { await EndApplyAsync(); }
        if (relaunch) _permissions.RequestElevation(_status);
    }

    private async Task RestoreAsync(MenuHistoryEntry deletion)
    {
        var blocks = deletion.Switches.Select(s => new MenuRequest(s, deletion.EntryName)).ToList();
        var change = await Task.Run(() => _controller.PutBack(deletion.Keys, blocks));
        _rescanRequested = true;
        // A copy that cannot be verified will not be next time either, and Undo last has to get to the changes before it.
        deletion.Undone = change.Error is null or MenuController.Altered;
        if (!change.IsEmpty)
        {
            Record(new() { EntryName = deletion.EntryName, IsDeletion = true, IsUndo = true, Switches = change.Changed });
            TrackRestart(change.Changed, on: false);
        }
        Report(change, $"Put back: {deletion.EntryName}", "Nothing left to put back.");
        await SaveAsync();
    }

    private bool CanRestoreAll() => !IsBusy && ChangedCount > 0;

    /// <summary>Turns on everything that carries PowerDesk's mark in the registry, whether or not history still lists it.</summary>
    [RelayCommand(CanExecute = nameof(CanRestoreAll))]
    public async Task RestoreAllAsync()
    {
        if (!TryBeginApply()) return;
        try
        {
            var changed = Entries.Where(e => e.IsOurs).ToList();
            if (changed.Count == 0)
            {
                _status.Set("Nothing to restore.", StatusKind.Info);
                return;
            }
            var name = changed.Count == 1 ? changed[0].Name : $"{changed.Count} entries";
            if (!_confirm.Confirm($"Turn {name} back on?\n\nThis turns on everything that PowerDesk turned off." +
                (History.Any(IsDeleted) ? " Deleted entries stay deleted. You can put them back from History." : ""),
                "Restore all", "Restore all")) return;
            var requests = changed.SelectMany(e => e.Changeable.Where(l => l.IsOurs).DistinctBy(l => l.Switch)
                .Select(l => new MenuRequest(l.Switch!, e.Name)));
            await ChangeAsync(requests, on: true, name);
        }
        finally { await EndApplyAsync(); }
    }

    // ---------------------------------------------------------------- Restarting Explorer

    /// <summary>Explorer reads the block list only when it starts, so remember what it still has until it does.</summary>
    private void TrackRestart(IEnumerable<MenuSwitch> changed, bool on)
    {
        ForgetPickedUp();
        foreach (var clsid in changed.Where(s => s.Kind == MenuSwitchKind.Component).Select(s => s.Key.ToUpperInvariant()))
        {
            var inUse = _settings.AwaitingRestart.TryGetValue(clsid, out var state) ? state : !on;
            if (inUse == on) _settings.AwaitingRestart.Remove(clsid);
            else
            {
                _settings.AwaitingRestart[clsid] = inUse;
                _settings.AwaitingRestartSince = DateTime.UtcNow;
            }
        }
        ShowRestartNotice();
    }

    private async Task UpdateRestartNoticeAsync()
    {
        if (!_settingsLoaded) return;
        var forgot = ForgetPickedUp();
        ShowRestartNotice();
        if (forgot) await SaveAsync();
    }

    private bool ForgetPickedUp()
    {
        if (_settings.AwaitingRestart.Count == 0 || _settings.AwaitingRestartSince is not { } since) return false;
        if (_system.ExplorerStarted is not { } started || started.ToUniversalTime() <= since.ToUniversalTime()) return false;
        _settings.AwaitingRestart.Clear();
        _settings.AwaitingRestartSince = null;
        return true;
    }

    private void ShowRestartNotice()
    {
        RestartNotice = _settings.AwaitingRestart.Count switch
        {
            0 => null,
            1 => "Restart File Explorer to finish 1 change. It reads extensions and app entries only when it starts.",
            var count => $"Restart File Explorer to finish {count} changes. It reads extensions and app entries only when it starts.",
        };
        RestartExplorerCommand.NotifyCanExecuteChanged();
    }

    private bool CanRestartExplorer() => !IsBusy && RestartNotice is not null;

    [RelayCommand(CanExecute = nameof(CanRestartExplorer))]
    public async Task RestartExplorerAsync()
    {
        if (!TryBeginApply()) return;
        try
        {
            if (!_confirm.Confirm("Restart File Explorer?\n\nThe taskbar and desktop disappear for a moment, and open folder windows close. " +
                "Let any file copies finish first.", "Restart File Explorer", "Restart", destructive: true)) return;
            _status.Set("Restarting File Explorer…", StatusKind.Info);
            await (_work = Task.Run(_system.RestartExplorer));
            _recent.Add("MenuDesk", "Restarted File Explorer");
            _status.Set("File Explorer restarted.", StatusKind.Success);
            await UpdateRestartNoticeAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Restart File Explorer", ex);
            _status.Set(ex is InvalidOperationException ? ex.Message
                : "Could not restart File Explorer. Sign out and back in to finish.", StatusKind.Error);
        }
        finally { await EndApplyAsync(); }
    }

    // ---------------------------------------------------------------- Details

    [RelayCommand]
    public void OpenFileLocation(MenuEntry? entry)
    {
        entry ??= SelectedEntry;
        if (entry is null) return;
        if (!File.Exists(entry.Program))
        {
            _status.Set(entry.Kind == MenuEntryKind.App ? "This entry comes from an app package, which has no file to show." : "File not found.",
                StatusKind.Warning);
            return;
        }
        try { using var explorer = System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{entry.Program}\""); }
        catch (Exception ex)
        {
            _log.Error("Open file location", ex);
            _status.Set("Could not open Explorer.", StatusKind.Error);
        }
    }

    [RelayCommand]
    public void CopyDetails(MenuEntry? entry)
    {
        entry ??= SelectedEntry;
        if (entry is null) return;
        if (ClipboardService.TrySetText(MenuDeskLogic.Details(entry))) _status.Set("Details copied.", StatusKind.Success);
        else _status.Set("Clipboard is busy; try again.", StatusKind.Warning);
    }
}
