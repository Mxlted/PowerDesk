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
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.MenuDesk.Models;
using PowerDesk.Modules.MenuDesk.Services;

namespace PowerDesk.Modules.MenuDesk.ViewModels;

public sealed partial class MenuDeskViewModel : ObservableObject
{
    private readonly ILogger _log;
    private readonly JsonStorageService _storage;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly IConfirmationService _confirm;
    private readonly IMenuSystem _system;
    private readonly MenuController _controller;
    private readonly string _settingsPath;
    private MenuDeskSettings _settings = new();
    /// <summary>The change or restart that is running now, or the last one.</summary>
    private Task _work = Task.CompletedTask;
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

    [ObservableProperty] private DateTime? _lastScan;
    [ObservableProperty] private string? _scanWarning;
    [ObservableProperty] internal partial string? SettingsWarning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(UndoLastCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartExplorerCommand))]
    private bool _isScanning;

    /// <summary>True while a change is being written, or while Explorer restarts.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(UndoLastCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartExplorerCommand))]
    private bool _isApplying;

    [ObservableProperty] private MenuEntry? _selectedEntry;

    /// <summary>Set while Explorer still uses the old state of a component.</summary>
    [ObservableProperty] private string? _restartNotice;

    public bool IsBusy => IsScanning || IsApplying;
    public bool HasScan { get; private set; }

    public int EntryCount   => Entries.Count(IsListed);
    public int OnCount      => Entries.Count(e => IsListed(e) && e.IsOn);
    public int OffCount     => Entries.Count(e => IsListed(e) && !e.IsOn);
    public int ChangedCount => Entries.Count(e => e.IsOurs);

    public MenuDeskViewModel(ILogger log, JsonStorageService storage, StatusService status, RecentActionsService recent,
        IconService icons, IConfirmationService confirm)
        : this(log, storage, status, recent, confirm, PathService.ModuleSettingsFile("MenuDesk"), new WindowsMenuSystem(log, icons))
    {
    }

    internal MenuDeskViewModel(ILogger log, JsonStorageService storage, StatusService status, RecentActionsService recent,
        IConfirmationService confirm, string settingsPath, IMenuSystem system)
    {
        _log = log;
        _storage = storage;
        _status = status;
        _recent = recent;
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
                s => s.History.All(h => h is not null && h.Switches.All(IsUsable)));
            if (_stopped) return;
            ShowWindowsEntries = _settings.ShowWindowsEntries;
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

    private async Task SaveAsync()
    {
        // Never overwrite the user's history with defaults when the load itself failed.
        if (!_settingsLoaded) return;
        _settings.ShowWindowsEntries = ShowWindowsEntries;
        _settings.History = History.ToList();
        if (await _storage.SaveAsync(_settingsPath, _settings))
            SettingsWarning = null;
        else
        {
            SettingsWarning = "MenuDesk settings could not be saved.";
            _status.Set(SettingsWarning, StatusKind.Warning);
        }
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
            if (entries.Count == 0)
            {
                _status.Set("Select one or more entries first.", StatusKind.Warning);
                return;
            }
            if (entries.Any(e => !Entries.Contains(e)))
            {
                _status.Set("This row is out of date. Select the entry again.", StatusKind.Warning);
                return;
            }
            if (entries is [{ LockReason: { } reason }])
            {
                _status.Set(reason, StatusKind.Warning);
                return;
            }
            var pending = entries.Where(e => RequestsFor(e, e.Locations, on).Any()).ToList();
            if (pending.Count == 0)
            {
                _status.Set($"Nothing to turn {(on ? "on" : "off")}.", StatusKind.Info);
                return;
            }
            if (!on && !ConfirmOff(pending)) return;
            var name = MenuDeskLogic.Shorten(pending.Select(e => e.Name).ToList(), 2);
            await ChangeAsync(pending.SelectMany(e => RequestsFor(e, e.Locations, on)), on, name);
        }
        finally { await EndApplyAsync(); }
    }

    /// <summary>One request per switch that has to change. Places can share a switch.</summary>
    private static IEnumerable<MenuRequest> RequestsFor(MenuEntry entry, IEnumerable<MenuLocation> locations, bool on) =>
        locations.Where(l => l.Switch is not null && l.IsOn != on).DistinctBy(l => l.Switch)
            .Select(l => new MenuRequest(l.Switch!, entry.Name, l.IsOn, l.Target));

    private bool ConfirmOff(IReadOnlyList<MenuEntry> entries)
    {
        // Blocking an app's command only affects its menu entry, but an extension can also supply icons, columns or property pages.
        var blocksExtension = entries.Any(e => e is { Kind: MenuEntryKind.Extension, UsesBlockList: true });
        if (entries.Count == 1)
            return !blocksExtension || _confirm.Confirm(
                $"Turn off '{entries[0].Name}'?\n\nWindows blocks this extension as a whole for your account, including any icons or property pages it adds. " +
                "The change shows after File Explorer restarts.",
                "Turn off extension", "Turn off");

        var names = string.Join("\n", entries.Take(8).Select(e => "  • " + e.Name));
        if (entries.Count > 8) names += $"\n  … and {entries.Count - 8} more";
        if (blocksExtension) names += "\n\nWindows blocks some of these extensions as a whole for your account, including any icons or property pages they add.";
        return _confirm.Confirm($"Turn off {entries.Count} entries?\n\n{names}", "Turn off entries", "Turn off");
    }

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
            History.Insert(0, new() { EntryName = name, TurnedOn = on, Switches = change.Changed, IsUndo = undo is not null });
            MenuDeskLogic.TrimHistory(History);
            TrackRestart(change.Changed, on);
        }
        Report(change, on, name);
        if (change.Changed.Count > 0 || undo is not null)
        {
            UndoLastCommand.NotifyCanExecuteChanged();
            await SaveAsync(); // After the report, so that a failure to save is what stays in the status bar.
        }
    }

    private void Report(MenuChange change, bool on, string name)
    {
        var outcome = $"{(on ? "Turned on" : "Turned off")}: {name}";
        if (change.Changed.Count > 0) _recent.Add("MenuDesk", change.Error is null ? outcome : $"{outcome} (in part)");

        if (change.Error is { } error)
            _status.Set(change.Changed.Count > 0 ? $"Only part of this changed. {error}" : error, StatusKind.Warning);
        else if (change.Changed.Count == 0)
            _status.Set($"Nothing left to turn {(on ? "on" : "off")}.", StatusKind.Info);
        else
            _status.Set(change.Changed.Any(s => s.Kind == MenuSwitchKind.Component) && RestartNotice is not null
                ? $"{outcome}. Restart File Explorer to see it." : $"{outcome}.", StatusKind.Success);
    }

    // ---------------------------------------------------------------- Undo and restore

    private MenuHistoryEntry? LastChange => History.FirstOrDefault(h => !h.IsUndo && !h.Undone);

    private bool CanUndoLast() => !IsBusy && LastChange is not null;

    [RelayCommand(CanExecute = nameof(CanUndoLast))]
    public async Task UndoLastAsync()
    {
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
            if (!_confirm.Confirm($"Turn {name} back on?\n\nThis removes every change that PowerDesk made to your right-click menus.",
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
