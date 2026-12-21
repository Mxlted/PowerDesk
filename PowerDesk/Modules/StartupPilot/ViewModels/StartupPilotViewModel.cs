using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.StartupPilot.Models;
using PowerDesk.Modules.StartupPilot.Services;

namespace PowerDesk.Modules.StartupPilot.ViewModels;

public sealed partial class StartupPilotViewModel : ObservableObject
{
    private readonly ILogger _log;
    private readonly JsonStorageService _storage;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly PermissionService _permissions;
    private readonly IConfirmationService _confirm;
    private readonly Func<bool, Task<StartupScanResult>> _scan;
    private readonly Func<Task<bool>> _refreshRegistration;
    private readonly StartupController _controller;
    private readonly string _settingsPath;
    private bool _initializing;
    private bool _settingsLoaded;
    private bool _rescanRequested;
    private bool _stopped;
    [ObservableProperty] internal partial string? SettingsWarning { get; private set; }
    [ObservableProperty] internal partial string? RegistrationWarning { get; private set; }

    public ObservableCollection<StartupItem> Items { get; } = new();
    public ObservableCollection<StartupHistoryEntry> History { get; } = new();
    public ICollectionView ItemsView { get; }
    public ICollectionView ServicesView { get; }
    public ICollectionView HistoryView { get; }

    public StartupPilotSettings Settings { get; private set; } = new();

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private StartupStatusFilter _statusFilter = StartupStatusFilter.All;
    [ObservableProperty] private StartupImpactFilter _impactFilter = StartupImpactFilter.All;
    [ObservableProperty] private bool _filterRegistry = true;
    [ObservableProperty] private bool _filterStartupFolder = true;
    [ObservableProperty] private bool _filterTaskScheduler = true;
    [ObservableProperty] private bool _filterService = true;
    [ObservableProperty] private bool _showMicrosoft;
    [ObservableProperty] private bool _confirmBeforeDisable = true;
    [ObservableProperty] private DateTime? _lastScan;
    [ObservableProperty] private string? _scanWarning;
    public bool HasScan { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(UndoLastCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetSelectedServiceAutomaticCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetSelectedServiceManualCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetSelectedServiceDisabledCommand))]
    private bool _isScanning;

    /// <summary>True while a toggle / service change is being applied on a worker thread.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(UndoLastCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetSelectedServiceAutomaticCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetSelectedServiceManualCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetSelectedServiceDisabledCommand))]
    private bool _isApplying;

    [ObservableProperty] private string _historySearchText = string.Empty;
    [ObservableProperty] private StartupItem? _selectedItem;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SetSelectedServiceAutomaticCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetSelectedServiceManualCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetSelectedServiceDisabledCommand))]
    private StartupItem? _selectedService;

    [ObservableProperty] private HistoryRetention _retention = HistoryRetention.Last100;

    public bool IsBusy => IsScanning || IsApplying;

    public int TotalCount     => Items.Count;
    public int StartupEntryCount => Items.Count(IsStartupEntry);
    public int EnabledCount   => Items.Count(i => IsStartupEntry(i) && i.Enabled);
    public int DisabledCount  => Items.Count(i => IsStartupEntry(i) && !i.Enabled);
    public int OrphanCount    => Items.Count(i => IsStartupEntry(i) && i.IsOrphaned);
    public int HighImpactCount   => Items.Count(i => IsStartupEntry(i) && i.Enabled && i.Impact == StartupImpact.High);
    public int MediumImpactCount => Items.Count(i => IsStartupEntry(i) && i.Enabled && i.Impact == StartupImpact.Medium);
    public int LowImpactCount    => Items.Count(i => IsStartupEntry(i) && i.Enabled && i.Impact == StartupImpact.Low);
    public int ServiceCount => Items.Count(i => i.Source == StartupSource.Service);
    public int AutomaticServiceCount => Items.Count(i => i.Source == StartupSource.Service && i.ServiceStartupType == ServiceStartupType.Automatic);
    public int ManualServiceCount => Items.Count(i => i.Source == StartupSource.Service && i.ServiceStartupType == ServiceStartupType.Manual);
    public int DisabledServiceCount => Items.Count(i => i.Source == StartupSource.Service && i.ServiceStartupType == ServiceStartupType.Disabled);

    public bool IsAdmin { get; }

    public StartupPilotViewModel(
        ILogger log,
        JsonStorageService storage,
        StatusService status,
        RecentActionsService recent,
        IconService icons,
        PermissionService permissions,
        IConfirmationService confirm,
        Func<Task<bool>> refreshRegistration)
        : this(log, storage, status, recent, permissions, confirm, PathService.ModuleSettingsFile("StartupPilot"),
            permissions.IsAdministrator, new StartupScanner(log, icons).ScanAsync, new WindowsStartupSystem(log),
            refreshRegistration)
    {
    }

    internal StartupPilotViewModel(
        ILogger log,
        JsonStorageService storage,
        StatusService status,
        RecentActionsService recent,
        PermissionService permissions,
        IConfirmationService confirm,
        string settingsPath,
        bool isAdmin,
        Func<bool, Task<StartupScanResult>> scan,
        IStartupSystem system,
        Func<Task<bool>> refreshRegistration)
    {
        _log = log;
        _storage = storage;
        _status = status;
        _recent = recent;
        _permissions = permissions;
        _confirm = confirm;
        IsAdmin = isAdmin;
        _scan = scan;
        _controller = new StartupController(log, system);
        _refreshRegistration = refreshRegistration;
        _settingsPath = settingsPath;

        // Keep independent views alive with this VM, including before the user first opens the page.
        ItemsView = new ListCollectionView(Items);
        ItemsView.Filter = ItemFilter;
        ItemsView.SortDescriptions.Add(new SortDescription(nameof(StartupItem.IsPinned), ListSortDirection.Descending));
        ItemsView.SortDescriptions.Add(new SortDescription(nameof(StartupItem.Name), ListSortDirection.Ascending));

        ServicesView = new ListCollectionView(Items);
        ServicesView.Filter = ServiceFilter;
        ServicesView.SortDescriptions.Add(new SortDescription(nameof(StartupItem.IsPinned), ListSortDirection.Descending));
        ServicesView.SortDescriptions.Add(new SortDescription(nameof(StartupItem.Name), ListSortDirection.Ascending));

        HistoryView = CollectionViewSource.GetDefaultView(History);
        HistoryView.Filter = HistoryFilter;
        HistoryView.SortDescriptions.Add(new SortDescription(nameof(StartupHistoryEntry.Timestamp), ListSortDirection.Descending));
        History.CollectionChanged += (_, _) => UndoLastCommand.NotifyCanExecuteChanged();
    }

    public async Task InitializeAsync()
    {
        _initializing = true;
        try
        {
            Settings = await _storage.LoadAsync(_settingsPath, () => new StartupPilotSettings(),
                s => s.History.All(h => h is not null)
                  && s.Pinned.All(p => p is not null)
                  && s.Notes.Values.All(n => n is not null));
            if (_stopped) return;
            ShowMicrosoft = Settings.ShowMicrosoftItems;
            ConfirmBeforeDisable = Settings.ConfirmBeforeDisable;
            LastScan = Settings.LastScan;
            Retention = Settings.Retention;
            History.Clear();
            foreach (var h in Settings.History.OrderByDescending(h => h.Timestamp)) History.Add(h);
            _settingsLoaded = true;
        }
        finally
        {
            _initializing = false;
        }

        if (Settings.AutoScanOnLaunch || _rescanRequested) await RescanAsync();
    }

    public Task ShutdownAsync(bool persist = true)
    {
        _stopped = true;
        _rescanRequested = false;
        return persist ? SaveAsync() : Task.CompletedTask;
    }

    private async Task SaveAsync()
    {
        // Never overwrite the user's notes/pins/history with defaults when the load itself failed.
        if (!_settingsLoaded) return;
        Settings.ShowMicrosoftItems = ShowMicrosoft;
        Settings.ConfirmBeforeDisable = ConfirmBeforeDisable;
        Settings.LastScan = LastScan;
        Settings.Retention = Retention;
        StartupPilotLogic.ApplyRetention(History, Retention, DateTime.Now);
        Settings.History = History.ToList();
        if (await _storage.SaveAsync(_settingsPath, Settings))
            SettingsWarning = null;
        else
        {
            SettingsWarning = "StartupPilot settings could not be saved.";
            _status.Set(SettingsWarning, StatusKind.Warning);
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        ItemsView.Refresh();
        ServicesView.Refresh();
    }
    partial void OnStatusFilterChanged(StartupStatusFilter value) => ItemsView.Refresh();
    partial void OnImpactFilterChanged(StartupImpactFilter value) => ItemsView.Refresh();
    partial void OnFilterRegistryChanged(bool value) => ItemsView.Refresh();
    partial void OnFilterStartupFolderChanged(bool value) => ItemsView.Refresh();
    partial void OnFilterTaskSchedulerChanged(bool value) => ItemsView.Refresh();
    partial void OnFilterServiceChanged(bool value) => ItemsView.Refresh();
    partial void OnShowMicrosoftChanged(bool value)
    {
        if (_initializing) return;
        // re-scan to actually include/exclude Microsoft items, since the scanner filters at the source.
        _ = RescanAsync();
    }
    partial void OnConfirmBeforeDisableChanged(bool value)
    {
        if (!_initializing) _ = SaveAsync();
    }
    partial void OnRetentionChanged(HistoryRetention value)
    {
        if (!_initializing) _ = SaveAsync();
    }
    partial void OnHistorySearchTextChanged(string value) => HistoryView.Refresh();

    private bool ItemFilter(object obj)
    {
        if (obj is not StartupItem i) return false;
        if (!IsStartupEntry(i)) return false;
        switch (i.Source)
        {
            case StartupSource.Registry      when !FilterRegistry: return false;
            case StartupSource.StartupFolder when !FilterStartupFolder: return false;
            case StartupSource.TaskScheduler when !FilterTaskScheduler: return false;
        }
        if (StatusFilter == StartupStatusFilter.Enabled  && !i.Enabled) return false;
        if (StatusFilter == StartupStatusFilter.Disabled &&  i.Enabled) return false;
        if (ImpactFilter == StartupImpactFilter.High   && i.Impact != StartupImpact.High)   return false;
        if (ImpactFilter == StartupImpactFilter.Medium && i.Impact != StartupImpact.Medium) return false;
        if (ImpactFilter == StartupImpactFilter.Low    && i.Impact != StartupImpact.Low)    return false;
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var q = SearchText.Trim();
            if (i.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                i.Publisher.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                i.CommandLine.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
                return false;
        }
        return true;
    }

    private bool ServiceFilter(object obj)
    {
        if (obj is not StartupItem i || i.Source != StartupSource.Service) return false;
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var q = SearchText.Trim();
            if (i.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                i.Publisher.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                i.CommandLine.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                i.Locator.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
                return false;
        }
        return true;
    }

    private bool HistoryFilter(object obj)
    {
        if (obj is not StartupHistoryEntry h) return true;
        if (string.IsNullOrWhiteSpace(HistorySearchText)) return true;
        var q = HistorySearchText.Trim();
        return h.ItemName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
            || h.Source.ToString().IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    [RelayCommand]
    public async Task RescanAsync()
    {
        // Callers outside the UI thread (tray menu handlers, shell hooks) are marshalled so every
        // collection / property mutation below happens on the dispatcher.
        if (!UiDispatcher.IsOnUiThread && System.Windows.Application.Current?.Dispatcher is { } dispatcher)
        {
            Func<Task> rescan = RescanAsync;
            await dispatcher.InvokeAsync(rescan).Task.Unwrap();
            return;
        }

        // A request that arrives while a scan is running (e.g. flipping "Microsoft" mid-scan) is queued
        // rather than dropped, so the list always reflects the latest options.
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
        _status.Set("Scanning startup items…", StatusKind.Info);
        try
        {
            var scan = await _scan(ShowMicrosoft);
            if (_stopped || _rescanRequested) return; // A newer request superseded this result.

            var selectedKey = SelectedItem is { } s ? NoteKey(s) : null;
            var selectedServiceKey = SelectedService is { } ss ? NoteKey(ss) : null;
            Items.Clear();
            foreach (var item in scan.Items)
            {
                var key = NoteKey(item);
                item.Note = Settings.Notes.GetValueOrDefault(key, string.Empty);
                item.IsPinned = Settings.Pinned.Contains(key);
                item.NeedsElevation = item.RequiresAdmin && !IsAdmin;
                Items.Add(item);
            }
            SelectedItem = selectedKey is null ? null : Items.FirstOrDefault(i => NoteKey(i) == selectedKey);
            SelectedService = selectedServiceKey is null ? null : Items.FirstOrDefault(i => NoteKey(i) == selectedServiceKey);
            HasScan = true;
            RaiseCounts();

            if (scan.FailedSources.Count == 0)
            {
                ScanWarning = null;
                LastScan = DateTime.Now;
                var message = $"Scan complete. {StartupEntryCount} startup entries, {ServiceCount} services.";
                _status.Set(message, StatusKind.Success);
                _recent.Add("StartupPilot", message);
            }
            else
            {
                var names = string.Join(", ", scan.FailedSources.Select(StartupPilotLogic.SourceLabel));
                ScanWarning = $"Incomplete scan. Could not read all items from {names}. Rescan to retry.";
                _status.Set(ScanWarning, StatusKind.Warning);
                _recent.Add("StartupPilot", ScanWarning);
            }
            await SaveAsync();
            if (!_stopped) await RefreshRegistrationAsync();
        }
        catch (Exception ex)
        {
            if (_stopped || _rescanRequested) return;
            _log.Error("Rescan", ex);
            ScanWarning = HasScan ? "Scan failed. Showing previous results. Rescan to retry."
                                  : "Scan failed. Rescan to retry or check the log in Settings.";
            _status.Set(ScanWarning, StatusKind.Error);
        }
    }

    private async Task RefreshRegistrationAsync()
    {
        try
        {
            if (await _refreshRegistration())
            {
                RegistrationWarning = null;
                return;
            }
        }
        catch (Exception ex) { _log.Warn($"Refresh startup registration: {ex.Message}"); }
        RegistrationWarning = "Could not sync the PowerDesk startup preference. Check Settings.";
        _status.Set(RegistrationWarning, StatusKind.Warning);
    }

    private void RaiseCounts()
    {
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(StartupEntryCount));
        OnPropertyChanged(nameof(EnabledCount));
        OnPropertyChanged(nameof(DisabledCount));
        OnPropertyChanged(nameof(OrphanCount));
        OnPropertyChanged(nameof(HighImpactCount));
        OnPropertyChanged(nameof(MediumImpactCount));
        OnPropertyChanged(nameof(LowImpactCount));
        OnPropertyChanged(nameof(ServiceCount));
        OnPropertyChanged(nameof(AutomaticServiceCount));
        OnPropertyChanged(nameof(ManualServiceCount));
        OnPropertyChanged(nameof(DisabledServiceCount));
    }

    private static bool IsStartupEntry(StartupItem item) => item.Source != StartupSource.Service;

    private static string NoteKey(StartupItem i) => StartupPilotLogic.NoteKey(i.Source, i.Locator);

    /// <summary>
    /// Runs a controller operation on a worker thread. Registry, Task Scheduler COM and sc.exe calls can
    /// each block for seconds; keeping them off the dispatcher keeps the window responsive.
    /// </summary>
    private async Task<StartupActionResult> RunControllerAsync(Func<StartupActionResult> operation)
    {
        try { return await Task.Run(operation); }
        catch (Exception ex)
        {
            _log.Error("Startup change", ex);
            return new StartupActionResult { Success = false, Message = ex.Message };
        }
    }

    private bool TryBeginApply()
    {
        if (IsBusy || !_settingsLoaded)
        {
            _status.Set("Wait for StartupPilot to finish before making a change.", StatusKind.Warning);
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
        if ((kind is StatusKind.Error or StatusKind.Warning) && _status.Kind == StatusKind.Success)
            _status.Set(message, kind);
    }

    private void RefreshViews()
    {
        ItemsView.Refresh();
        ServicesView.Refresh();
        RaiseCounts();
    }

    [RelayCommand]
    public Task ToggleItemAsync(StartupItem? item)
    {
        item ??= SelectedItem;
        if (item is null) return Task.CompletedTask;
        if (item.Source == StartupSource.Service)
            return SetServiceStartupTypeAsync(item, item.ServiceStartupType == ServiceStartupType.Automatic
                ? ServiceStartupType.Disabled : ServiceStartupType.Automatic);

        return ApplySingleAsync(item, !item.Enabled);
    }

    private bool ConfirmChange(StartupItem item, bool enabled, ServiceStartupType? mode, StartupHistoryEntry? undo)
    {
        if (undo is { TargetFingerprint: null })
            return _confirm.Confirm($"Older history cannot verify the original command. Restore '{item.Name}' to {undo.OldValueLabel}?\n\nCurrent command\n{item.CommandLine}",
                "Confirm undo", "Restore", destructive: true);
        if (mode == ServiceStartupType.Automatic)
            return _confirm.Confirm($"Set '{item.Name}' to Automatic?\n\nThis service can start when Windows starts.",
                "Confirm service startup type", "Set automatic", destructive: true);
        if (!ConfirmBeforeDisable || enabled || mode == ServiceStartupType.Manual) return true;
        if (mode == ServiceStartupType.Disabled)
            return _confirm.Confirm($"Disable service '{item.Name}'?\n\nDisabled services cannot start until their startup type is changed again.",
                "Confirm service disable", "Disable service", destructive: true);
        return _confirm.Confirm($"Disable '{item.Name}'?\n\n{item.CommandLine}", "Confirm disable", "Disable", destructive: true);
    }

    private async Task ApplySingleAsync(StartupItem item, bool enabled, ServiceStartupType? mode = null,
        StartupHistoryEntry? undo = null)
    {
        if (!TryBeginApply()) return;
        try
        {
            if (!Items.Contains(item))
            {
                _status.Set("This row is out of date. Select the item again.", StatusKind.Warning);
                return;
            }
            if (item.NeedsElevation || (item.Source == StartupSource.Service && !IsAdmin))
            {
                _status.Set("Administrator privileges are required to change that item.", StatusKind.Warning);
                return;
            }
            if (!ConfirmChange(item, enabled, mode, undo)) return;
            var result = await ChangeAsync(item, enabled, mode, undo);
            if (result.Success)
            {
                RefreshViews();
                var action = undo is not null ? "Undo" : item.StatusLabel;
                _recent.Add("StartupPilot", $"{action}: {item.Name}");
                _status.Set(undo is not null ? "Undid last change." : result.Message, StatusKind.Success);
                await SaveAsync();
            }
            else
            {
                _status.Set(result.Message, result.NeedsElevation || result.RequiresRescan ? StatusKind.Warning : StatusKind.Error);
            }
            if (StartupPilotLogic.IsPowerDeskRegistration(item)) await RefreshRegistrationAsync();
        }
        finally { await EndApplyAsync(); }
    }

    private async Task<StartupActionResult> ChangeAsync(StartupItem item, bool enabled,
        ServiceStartupType? mode = null, StartupHistoryEntry? undo = null)
    {
        var result = await RunControllerAsync(() => _controller.Change(item, enabled, mode));
        if (result.VerifiedItem is not { } verified) return result;

        var entry = new StartupHistoryEntry
        {
            ItemName = item.Name, Source = item.Source, Scope = item.Scope,
            ItemLocator = verified.Locator, TargetFingerprint = StartupPilotLogic.TargetFingerprint(verified),
            OldEnabled = item.Enabled, NewEnabled = verified.Enabled,
            OldServiceStartupType = mode.HasValue ? item.ServiceStartupType : null,
            NewServiceStartupType = mode, IsUndo = undo is not null,
        };
        MigrateItemMetadata(item, NoteKey(item), verified.Locator);
        item.Locator = verified.Locator;
        item.CommandLine = verified.CommandLine;
        item.TargetPath = verified.TargetPath;
        item.Enabled = verified.Enabled;
        item.ServiceStartupType = verified.ServiceStartupType;
        if (undo is not null) undo.Undone = true;
        History.Insert(0, entry);
        return result;
    }

    [RelayCommand]
    public async Task AddStartupEntryAsync()
    {
        string[] files;
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Add to Startup",
                Filter = "Programs and shortcuts|*.exe;*.lnk;*.url;*.bat;*.cmd;*.ps1;*.vbs;*.msc|All files|*.*",
                Multiselect = true,
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() != true) return;
            files = dlg.FileNames;
        }
        catch (Exception ex)
        {
            _log.Error("Add startup entry (picker)", ex);
            _status.Set("Could not open the file picker.", StatusKind.Warning);
            return;
        }
        await AddStartupEntriesAsync(files);
    }

    /// <summary>
    /// Adds dropped/picked programs to the current user's Startup folder (as shortcuts) after one
    /// confirmation, then rescans so they show up in the list. Never throws.
    /// </summary>
    public async Task AddStartupEntriesAsync(IEnumerable<string>? paths)
    {
        var (files, folders, missing) = StartupPilotLogic.PickStartupDropTargets(paths, File.Exists, Directory.Exists);
        if (files.Count == 0)
        {
            _status.Set(folders > 0
                ? "Folders cannot be launched at sign-in. Drop the program or shortcut itself."
                : "Dropped items are not files on disk.", StatusKind.Warning);
            return;
        }

        var preview = string.Join("\n", files.Take(6).Select(f => "  • " + Path.GetFileName(f)));
        if (files.Count > 6) preview += $"\n  … and {files.Count - 6} more";
        var prompt = files.Count == 1
            ? $"Add '{Path.GetFileName(files[0])}' to your Startup folder?\n\nIt will launch every time you sign in. You can disable it from this list later or delete the shortcut from the Startup folder."
            : $"Add {files.Count} items to your Startup folder?\n\n{preview}\n\nThey will launch every time you sign in. You can disable them from this list later or delete the shortcuts from the Startup folder.";
        if (!TryBeginApply()) return;
        var added = new List<string>();
        var failed = new List<string>();
        try
        {
            if (!_confirm.Confirm(prompt, "Add to startup", "Add to startup", destructive: false)) return;
            foreach (var file in files)
            {
                var result = await RunControllerAsync(() => _controller.AddStartupFolderEntry(file));
                if (result.UpdatedLocator is { } locator) added.Add(locator);
                if (!result.Success || result.UpdatedLocator is null) failed.Add($"{Path.GetFileName(file)}: {result.Message}");
            }
        }
        finally
        {
            if (added.Count > 0) _rescanRequested = true;
            await EndApplyAsync();
        }

        if (added.Count > 0)
        {
            _recent.Add("StartupPilot", added.Count == 1
                ? $"Added to startup: {Path.GetFileNameWithoutExtension(added[0])}"
                : $"Added {added.Count} startup entries.");
            var created = Items.FirstOrDefault(i => i.Source == StartupSource.StartupFolder
                && string.Equals(i.Locator, added[0], StringComparison.OrdinalIgnoreCase));
            if (created is not null) SelectedItem = created;
        }

        var summary = added.Count switch
        {
            0 => "Nothing was added.",
            1 => $"Added '{Path.GetFileNameWithoutExtension(added[0])}' to your Startup folder.",
            _ => $"Added {added.Count} entries to your Startup folder.",
        };
        if (failed.Count > 0) summary += " " + string.Join(" ", failed);
        if (folders > 0) summary += $" {folders} folder(s) skipped.";
        if (missing > 0) summary += $" {missing} item(s) not found.";
        if (added.Count > 0 && ScanWarning is not null) summary += " " + ScanWarning;
        _status.Set(summary, added.Count == 0 ? StatusKind.Error :
            failed.Count > 0 || folders > 0 || missing > 0 || ScanWarning is not null ? StatusKind.Warning : StatusKind.Success);
    }

    [RelayCommand]
    public async Task BulkEnableAsync(System.Collections.IList? selection)
    {
        await BulkSetAsync(selection, enable: true);
    }
    [RelayCommand]
    public async Task BulkDisableAsync(System.Collections.IList? selection)
    {
        await BulkSetAsync(selection, enable: false);
    }
    private async Task BulkSetAsync(System.Collections.IList? selection, bool enable)
    {
        var items = selection?.OfType<StartupItem>().Distinct().ToList() ?? [];
        if (items.Count == 0)
        {
            _status.Set("Select rows in the table first.", StatusKind.Warning);
            return;
        }
        var skippedServices = items.RemoveAll(i => i.Source == StartupSource.Service);
        if (items.Count == 0)
        {
            _status.Set("Service items must be changed one at a time.", StatusKind.Warning);
            return;
        }
        var pending = items.Where(i => i.Enabled != enable).ToList();
        if (pending.Count == 0)
        {
            _status.Set($"All selected items are already {(enable ? "enabled" : "disabled")}.", StatusKind.Info);
            return;
        }
        if (!TryBeginApply()) return;
        try
        {
            if (!enable && ConfirmBeforeDisable &&
                !_confirm.Confirm($"Disable {pending.Count} item(s)?", "Confirm bulk disable", "Disable items", destructive: true))
                return;

            int changed = 0, needAdmin = 0, failed = 0, unverified = 0;
            foreach (var item in pending)
            {
                if (!Items.Contains(item)) { unverified++; continue; }
                if (item.NeedsElevation) { needAdmin++; continue; }
                var result = await ChangeAsync(item, enable);
                if (result.Success) changed++;
                else if (result.NeedsElevation) needAdmin++;
                else
                {
                    if (result.RequiresRescan) unverified++;
                    else failed++;
                    _log.Warn($"Bulk {(enable ? "enable" : "disable")} '{item.Name}': {result.Message}");
                }
            }

            var msg = $"{changed} changed.";
            if (needAdmin > 0) msg += $" {needAdmin} need administrator.";
            if (unverified > 0) msg += $" {unverified} changed externally or could not be verified. Rescan to check.";
            if (failed > 0) msg += $" {failed} failed (see log).";
            if (skippedServices > 0) msg += $" {skippedServices} service item(s) skipped.";
            _status.Set(msg, failed + needAdmin + skippedServices + unverified > 0 ? StatusKind.Warning : StatusKind.Success);
            if (changed > 0)
            {
                RefreshViews();
                _recent.Add("StartupPilot", $"Bulk {(enable ? "enable" : "disable")}: {msg}");
                await SaveAsync();
            }
            if (pending.Any(StartupPilotLogic.IsPowerDeskRegistration)) await RefreshRegistrationAsync();
        }
        finally { await EndApplyAsync(); }
    }

    private bool CanChangeSelectedService() => SelectedService is not null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanChangeSelectedService))]
    public async Task SetSelectedServiceAutomaticAsync() =>
        await SetServiceStartupTypeAsync(SelectedService, ServiceStartupType.Automatic);

    [RelayCommand(CanExecute = nameof(CanChangeSelectedService))]
    public async Task SetSelectedServiceManualAsync() =>
        await SetServiceStartupTypeAsync(SelectedService, ServiceStartupType.Manual);

    [RelayCommand(CanExecute = nameof(CanChangeSelectedService))]
    public async Task SetSelectedServiceDisabledAsync() =>
        await SetServiceStartupTypeAsync(SelectedService, ServiceStartupType.Disabled);

    public async Task SetServiceStartupTypeAsync(StartupItem? item, ServiceStartupType startupType)
    {
        if (item is null) return;
        if (item.Source != StartupSource.Service)
        {
            _status.Set("Select a service first.", StatusKind.Warning);
            return;
        }
        if (!StartupPilotLogic.IsServiceMode(startupType) || !StartupPilotLogic.IsServiceMode(item.ServiceStartupType))
        {
            _status.Set("Unknown service startup type. Rescan before trying again.", StatusKind.Warning);
            return;
        }
        if (item.ServiceStartupType == startupType)
        {
            _status.Set($"Service is already {item.StartupTypeLabel}.", StatusKind.Info);
            return;
        }
        await ApplySingleAsync(item, startupType == ServiceStartupType.Automatic, startupType);
    }

    private StartupHistoryEntry? LastChange => History.FirstOrDefault(h => !h.IsUndo && !h.Undone);

    private bool CanUndoLast() => !IsBusy && LastChange is { } last && StartupPilotLogic.IsUndoable(last);

    [RelayCommand(CanExecute = nameof(CanUndoLast))]
    public async Task UndoLastAsync()
    {
        if (LastChange is not { } last || !StartupPilotLogic.IsUndoable(last))
        {
            _status.Set("Nothing to undo.", StatusKind.Info);
            return;
        }
        var item = Items.FirstOrDefault(i => StartupPilotLogic.MatchesHistory(last, i));
        if (item is null)
        {
            _status.Set("The last changed item is missing or no longer matches history. Rescan before undoing.", StatusKind.Warning);
            return;
        }
        await ApplySingleAsync(item, last.OldEnabled, last.OldServiceStartupType, last);
    }

    [RelayCommand]
    public void OpenFileLocation(StartupItem? item)
    {
        item ??= SelectedItem;
        if (item is null) return;
        var path = item.TargetPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            _status.Set("Target file not found.", StatusKind.Warning);
            return;
        }
        try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Exception ex)
        {
            _log.Error("Open file location", ex);
            _status.Set("Could not open Explorer.", StatusKind.Error);
        }
    }

    [RelayCommand]
    public void CopyCommandLine(StartupItem? item)
    {
        item ??= SelectedItem;
        if (item is null) return;
        if (ClipboardService.TrySetText(item.CommandLine)) _status.Set("Command line copied.", StatusKind.Success);
        else _status.Set("Clipboard is busy; try again.", StatusKind.Warning);
    }

    [RelayCommand]
    public async Task TogglePinnedAsync(StartupItem? item)
    {
        item ??= SelectedItem;
        if (item is null || !Items.Contains(item)) return;
        item.IsPinned = !item.IsPinned;
        var key = NoteKey(item);
        if (item.IsPinned) Settings.Pinned.Add(key);
        else Settings.Pinned.Remove(key);
        ItemsView.Refresh();
        ServicesView.Refresh();
        await SaveAsync();
    }

    public async Task SetNoteAsync(StartupItem item, string note)
    {
        if (!Items.Contains(item))
        {
            _status.Set("The item changed. Select it again to edit its note.", StatusKind.Warning);
            return;
        }
        item.Note = note ?? string.Empty;
        var key = NoteKey(item);
        if (string.IsNullOrWhiteSpace(item.Note)) Settings.Notes.Remove(key);
        else Settings.Notes[key] = item.Note;
        await SaveAsync();
    }

    private void MigrateItemMetadata(StartupItem item, string oldKey, string updatedLocator)
    {
        var newKey = StartupPilotLogic.NoteKey(item.Source, updatedLocator);
        if (string.Equals(oldKey, newKey, StringComparison.Ordinal)) return;

        var hadNote = Settings.Notes.Remove(oldKey, out var note);
        var noteToKeep = string.IsNullOrWhiteSpace(item.Note) ? note : item.Note;
        if ((hadNote || !string.IsNullOrWhiteSpace(item.Note)) && !string.IsNullOrWhiteSpace(noteToKeep))
            Settings.Notes[newKey] = noteToKeep;

        if (Settings.Pinned.Remove(oldKey) || item.IsPinned)
            Settings.Pinned.Add(newKey);
    }

    [RelayCommand]
    public void ExportHistoryCsv()
    {
        if (History.Count == 0)
        {
            _status.Set("History is empty; nothing to export.", StatusKind.Info);
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"startuppilot-history-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            Filter = "CSV files (*.csv)|*.csv|All files|*.*",
        };
        if (dlg.ShowDialog() == true) ExportHistory(dlg.FileName);
    }

    internal void ExportHistory(string file)
    {
        try
        {
            // UTF-8 with BOM so Excel reads non-ASCII item names correctly.
            using (var w = new StreamWriter(file, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
            {
                w.WriteLine("Timestamp,Item,Source,Scope,Old,New");
                foreach (var h in History)
                    w.WriteLine(StartupPilotLogic.CsvLine(h.TimestampDisplay, h.ItemName, h.Source.ToString(), h.Scope, h.OldValueLabel, h.NewValueLabel));
            }
            _status.Set("History exported.", StatusKind.Success);
        }
        catch (Exception ex)
        {
            _log.Error("Export history", ex);
            _status.Set("Export failed.", StatusKind.Error);
        }
    }

    [RelayCommand]
    public void RelaunchAsAdmin() => _permissions.RequestElevation(_status);
}
