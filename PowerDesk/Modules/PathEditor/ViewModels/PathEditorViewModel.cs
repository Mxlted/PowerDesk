using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.PathEditor.Models;
using PowerDesk.Modules.PathEditor.Services;
using DialogResult = System.Windows.Forms.DialogResult;
using FolderBrowserDialog = System.Windows.Forms.FolderBrowserDialog;

namespace PowerDesk.Modules.PathEditor.ViewModels;

public sealed partial class PathEditorViewModel : ObservableObject
{
    private readonly ILogger _log;
    private readonly JsonStorageService _storage;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly PermissionService _permissions;
    private readonly IConfirmationService _confirm;
    private readonly IPathStore _store;
    private readonly string _settingsPath;
    private (PathScope Scope, string Value)? _loadedPath;
    private bool _loading;
    private bool _suppressScopeHandler;
    private int _validationVersion;

    public ObservableCollection<PathEntry> Entries { get; } = new();
    public ObservableCollection<PathBackup> Backups { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAdminHint))]
    [NotifyCanExecuteChangedFor(nameof(SavePathCommand))]
    private PathScope _selectedScope = PathScope.User;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedEntryCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveSelectedUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveSelectedDownCommand))]
    private PathEntry? _selectedEntry;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddEntryCommand))]
    private string _newEntry = string.Empty;

    [ObservableProperty] private DateTime? _lastLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(ValidateEntriesCommand))]
    private bool _isValidating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(SavePathCommand))]
    [NotifyCanExecuteChangedFor(nameof(ValidateEntriesCommand))]
    private bool _isSaving;

    [ObservableProperty] private bool _isDirty;

    public bool IsAdmin => _permissions.IsAdministrator;
    public bool ShowAdminHint => SelectedScope == PathScope.Machine && !IsAdmin;
    public bool IsBusy => IsValidating || IsSaving;
    public bool HasEntries => Entries.Count > 0;
    public bool HasBackups => Backups.Count > 0;
    public int EntryCount => Entries.Count;
    public int MissingCount => Entries.Count(e => e.IsMissing);
    public int DuplicateCount => Entries.Count(e => e.IsDuplicate);
    public string RawPath => PathLogic.Join(Entries.Select(e => e.Value));

    public PathEditorViewModel(
        ILogger log,
        JsonStorageService storage,
        StatusService status,
        RecentActionsService recent,
        PermissionService permissions,
        IConfirmationService confirm)
        : this(log, storage, status, recent, permissions, confirm, new RegistryPathStore())
    {
    }

    internal PathEditorViewModel(
        ILogger log,
        JsonStorageService storage,
        StatusService status,
        RecentActionsService recent,
        PermissionService permissions,
        IConfirmationService confirm,
        IPathStore store,
        string? settingsPath = null)
    {
        _log = log;
        _storage = storage;
        _status = status;
        _recent = recent;
        _permissions = permissions;
        _confirm = confirm;
        _store = store;
        _settingsPath = settingsPath ?? PathService.ModuleSettingsFile("PathEditor");
    }

    public async Task InitializeAsync()
    {
        var settings = await _storage.LoadAsync(_settingsPath, () => new PathEditorSettings(),
            s => s.Backups.All(b => b is not null && Enum.IsDefined(b.Scope)));
        ReplaceBackups(settings.Backups.OrderByDescending(b => b.Timestamp));
        LoadPathCore(announce: false);
    }

    partial void OnSelectedScopeChanged(PathScope oldValue, PathScope newValue)
    {
        if (_loading || _suppressScopeHandler) return;
        var canSwitch = !IsSaving && (!IsDirty ||
            _confirm.Confirm($"Discard unsaved changes to the {oldValue} PATH and switch to {newValue}?", "Switch scope", "Discard and switch", destructive: true));
        if (!canSwitch || !LoadPathCore())
        {
            // Revert after the binding finishes its own update, otherwise the ComboBox keeps the rejected value.
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() =>
            {
                _suppressScopeHandler = true;
                try { SelectedScope = oldValue; }
                finally { _suppressScopeHandler = false; }
            }), DispatcherPriority.Background);
        }
    }

    [RelayCommand]
    private void LoadPath()
    {
        if (IsSaving) return;
        if (IsDirty && !_confirm.Confirm($"Discard unsaved changes and reload the {SelectedScope} PATH?", "Reload PATH", "Discard and reload", destructive: true))
            return;
        LoadPathCore();
    }

    /// <param name="announce">False for the startup load, which must not take over the shared status bar.</param>
    private bool LoadPathCore(bool announce = true)
    {
        try
        {
            _loading = true;
            var value = _store.Read(SelectedScope);
            ReplaceEntries(PathLogic.Split(value));
            _loadedPath = (SelectedScope, value);
            LastLoaded = DateTime.Now;
            IsDirty = false;
            if (announce) _status.Set($"{SelectedScope} PATH loaded ({Entries.Count} entries).", StatusKind.Success);
        }
        catch (Exception ex)
        {
            // Preserve a draft on failed reload. A failed switch reverts the scope instead.
            if (_loadedPath?.Scope == SelectedScope)
            {
                _loadedPath = null;
                LastLoaded = null;
            }
            _log.Error("Load PATH", ex);
            _status.Set($"Could not load {SelectedScope} PATH: {ex.Message}", StatusKind.Error);
            return false;
        }
        finally
        {
            _loading = false;
            SavePathCommand.NotifyCanExecuteChanged();
        }
        _ = ValidateCoreAsync(announce: false);
        return true;
    }

    private bool CanAddEntry() => !string.IsNullOrWhiteSpace(NewEntry);

    [RelayCommand(CanExecute = nameof(CanAddEntry))]
    private void AddEntry()
    {
        var value = NewEntry.Trim();
        var problem = PathLogic.ValidateNewEntry(value);
        if (problem is not null)
        {
            _status.Set(problem, StatusKind.Warning);
            return;
        }
        var entry = AppendEntry(value);
        NewEntry = string.Empty;
        _status.Set(entry.IsDuplicate
            ? $"Added '{value}' (already present in this PATH)."
            : $"Added '{value}'. Press Save to apply.", entry.IsDuplicate ? StatusKind.Warning : StatusKind.Info);
    }

    /// <summary>
    /// Adds every folder from a drag-drop payload (files contribute their folder) as new entries at the
    /// end of the PATH. Nothing is written until Save. Returns the number of entries added.
    /// </summary>
    public int AddEntriesFromDrop(IEnumerable<string>? paths)
    {
        if (IsSaving) return 0;
        var (folders, ignored) = PathLogic.ResolveDropFolders(paths, System.IO.Directory.Exists, System.IO.File.Exists);
        if (folders.Count == 0)
        {
            _status.Set("Dropped items are not folders or files on disk.", StatusKind.Warning);
            return 0;
        }

        var added = 0;
        var duplicates = 0;
        var rejected = 0;
        foreach (var folder in folders)
        {
            if (PathLogic.ValidateNewEntry(folder) is not null) { rejected++; continue; }
            var entry = AppendEntry(folder);
            added++;
            if (entry.IsDuplicate) duplicates++;
        }

        var message = added == 1
            ? $"Added '{Entries[^1].Value}'. Press Save to apply."
            : $"Added {added} folder(s). Press Save to apply.";
        if (duplicates > 0) message += $" {duplicates} already present in this PATH.";
        if (rejected > 0) message += $" {rejected} skipped (not a valid folder path).";
        if (ignored > 0) message += $" {ignored} dropped item(s) ignored.";
        _status.Set(message, duplicates > 0 || rejected > 0 ? StatusKind.Warning : StatusKind.Info);
        return added;
    }

    private PathEntry AppendEntry(string value)
    {
        var entry = new PathEntry { Value = value };
        AddTrackedEntry(entry);
        SelectedEntry = entry;
        MarkDirty();
        ValidateDuplicates();
        RefreshEntryCommands();
        _ = ValidateSingleAsync(entry);
        return entry;
    }

    [RelayCommand]
    private void BrowseFolder()
    {
        try
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "Select a PATH folder",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false,
            };
            if (dlg.ShowDialog() == DialogResult.OK) NewEntry = dlg.SelectedPath;
        }
        catch (Exception ex)
        {
            _log.Error("Browse folder", ex);
            _status.Set("The folder picker could not be opened.", StatusKind.Warning);
        }
    }

    private bool HasSelection() => SelectedEntry is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void RemoveSelectedEntry()
    {
        if (SelectedEntry is null) return;
        var index = Entries.IndexOf(SelectedEntry);
        if (index < 0) return;
        SelectedEntry.PropertyChanged -= OnEntryPropertyChanged;
        Entries.RemoveAt(index);
        SelectedEntry = Entries.Count == 0 ? null : Entries[Math.Clamp(index, 0, Entries.Count - 1)];
        MarkDirty();
        ValidateDuplicates();
        RefreshEntryCommands();
    }

    private bool CanMoveUp() => SelectedEntry is not null && Entries.IndexOf(SelectedEntry) > 0;

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveSelectedUp()
    {
        var entry = SelectedEntry;
        if (entry is null) return;
        var index = Entries.IndexOf(entry);
        if (index <= 0) return;
        Entries.Move(index, index - 1);
        SelectedEntry = entry;
        MarkDirty();
        ValidateDuplicates();
        RefreshEntryCommands();
    }

    private bool CanMoveDown() => SelectedEntry is not null && Entries.IndexOf(SelectedEntry) is var i && i >= 0 && i < Entries.Count - 1;

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveSelectedDown()
    {
        var entry = SelectedEntry;
        if (entry is null) return;
        var index = Entries.IndexOf(entry);
        if (index < 0 || index >= Entries.Count - 1) return;
        Entries.Move(index, index + 1);
        SelectedEntry = entry;
        MarkDirty();
        ValidateDuplicates();
        RefreshEntryCommands();
    }

    private bool CanValidate() => !IsValidating && !IsSaving;

    [RelayCommand(CanExecute = nameof(CanValidate))]
    private Task ValidateEntriesAsync() => ValidateCoreAsync(announce: true);

    /// <summary>
    /// Checks every entry's folder off the UI thread. Results are written back to the exact
    /// PathEntry objects that were snapshotted, so edits made while the check runs cannot
    /// mis-align rows; a newer validation supersedes an older one.
    /// </summary>
    private async Task ValidateCoreAsync(bool announce)
    {
        var version = ++_validationVersion;
        var priorMessage = _status.Message;
        ValidateDuplicates();
        var snapshot = Entries.Select(e => (Entry: e, Value: e.Value)).ToList();
        IsValidating = true;
        try
        {
            var exists = await Task.Run(() => snapshot.Select(s => PathLogic.EntryExists(s.Value)).ToList());
            if (version != _validationVersion) return;
            UiDispatcher.Invoke(() =>
            {
                for (var i = 0; i < snapshot.Count; i++)
                {
                    var (entry, value) = snapshot[i];
                    if (!string.Equals(entry.Value, value, StringComparison.Ordinal))
                        continue; // edited meanwhile; leave it "Unchecked"
                    entry.IsMissing = !exists[i];
                    entry.IsValidated = true;
                }
                RaiseCounts();
            });
            if (announce && !IsSaving && _status.Message == priorMessage)
                _status.Set($"Validated {snapshot.Count} entries. {MissingCount} missing, {DuplicateCount} duplicate.");
        }
        catch (Exception ex)
        {
            _log.Error("Validate PATH entries", ex);
            if (announce && version == _validationVersion && _status.Message == priorMessage)
                _status.Set($"Validation failed. {ex.Message}", StatusKind.Error);
        }
        finally
        {
            if (version == _validationVersion) IsValidating = false;
        }
    }

    private async Task ValidateSingleAsync(PathEntry entry)
    {
        var value = entry.Value;
        try
        {
            var exists = await Task.Run(() => PathLogic.EntryExists(value));
            UiDispatcher.Invoke(() =>
            {
                if (!string.Equals(entry.Value, value, StringComparison.Ordinal)) return;
                entry.IsMissing = !exists;
                entry.IsValidated = true;
                RaiseCounts();
            });
        }
        catch (Exception ex)
        {
            _log.Error("Validate PATH entry", ex);
        }
    }

    private bool CanSave() => !IsSaving && _loadedPath?.Scope == SelectedScope && (SelectedScope == PathScope.User || IsAdmin);

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SavePathAsync()
    {
        if (IsSaving) return;
        if (SelectedScope == PathScope.Machine && !IsAdmin)
        {
            _status.Set("Administrator privileges are required to save the Machine PATH.", StatusKind.Warning);
            return;
        }
        if (_loadedPath is not { } loaded || loaded.Scope != SelectedScope)
        {
            _status.Set("Reload this PATH before saving.", StatusKind.Warning);
            return;
        }
        for (var i = 0; i < Entries.Count; i++)
        {
            if (PathLogic.ValidateNewEntry(Entries[i].Value) is not { } problem) continue;
            SelectedEntry = Entries[i];
            _status.Set($"Entry {i + 1} needs attention. {problem}", StatusKind.Warning);
            return;
        }
        var scope = loaded.Scope;
        var raw = RawPath;
        var count = Entries.Count;
        if (!IsDirty || raw == loaded.Value)
        {
            IsDirty = false;
            _status.Set("There are no PATH changes to save.");
            return;
        }
        var summary = count == 0
            ? $"Clear every entry from the {scope} PATH? Programs may stop working. PowerDesk will save a backup first."
            : $"Save {count} entries to the {scope} PATH? PowerDesk will save a backup first.";
        if (!_confirm.Confirm(summary, "Save PATH", "Save PATH", destructive: count == 0 || scope == PathScope.Machine))
            return;

        var conflict = $"The {scope} PATH changed outside PowerDesk. Your edits are still here. Copy them before reloading.";
        IsSaving = true;
        try
        {
            var current = await Task.Run(() => _store.Read(scope));
            if (current != loaded.Value)
            {
                _status.Set(conflict, StatusKind.Warning);
                return;
            }
            var history = PathLogic.WithBackup(Backups, scope, current, DateTime.Now);
            if (!await SaveBackupsAsync(history))
            {
                _status.Set($"Backup failed. The {scope} PATH was left unchanged.", StatusKind.Error);
                return;
            }
            if (!await Task.Run(() => _store.TryWrite(scope, current, raw)))
            {
                _status.Set(conflict, StatusKind.Warning);
                return;
            }
            _loadedPath = (scope, raw);
            IsDirty = RawPath != raw;
            LastLoaded = DateTime.Now;
            _recent.Add("PathEditor", $"Saved {scope} PATH with {count} entries.");
            _status.Set(IsDirty
                ? $"{scope} PATH saved. Newer edits are still unsaved."
                : $"{scope} PATH saved. Open a new console to use it.", StatusKind.Success);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            _log.Error("Save PATH", ex);
            _status.Set($"Access denied writing the {scope} PATH: {ex.Message}", StatusKind.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Save PATH", ex);
            _status.Set($"Could not save the {scope} PATH: {ex.Message}", StatusKind.Error);
        }
        finally
        {
            IsSaving = false;
        }
    }

    /// <summary>Loads a backup into the editor without writing anything; the user reviews and saves.</summary>
    [RelayCommand]
    private void RestoreBackup(PathBackup? backup)
    {
        if (backup is null || IsSaving) return;
        if (IsDirty && !_confirm.Confirm("Discard unsaved changes and load this backup into the editor?", "Restore backup", "Load backup", destructive: true))
            return;
        try
        {
            var current = _store.Read(backup.Scope);
            _loading = true;
            SelectedScope = backup.Scope;
            ReplaceEntries(PathLogic.Split(backup.Value));
            _loadedPath = (backup.Scope, current);
            LastLoaded = DateTime.Now;
            SavePathCommand.NotifyCanExecuteChanged();
        }
        catch (Exception ex)
        {
            _log.Error("Read PATH before restoring a backup", ex);
            _status.Set($"Could not read the current {backup.Scope} PATH. Your edits are unchanged.", StatusKind.Error);
            return;
        }
        finally
        {
            _loading = false;
        }
        IsDirty = true;
        _status.Set($"Loaded the {backup.Scope} PATH backup from {backup.TimestampLabel}. Review the entries and press Save to apply it.", StatusKind.Info);
        _ = ValidateCoreAsync(announce: false);
    }

    [RelayCommand]
    private async Task DeleteBackupAsync(PathBackup? backup)
    {
        if (backup is null || IsSaving || !Backups.Contains(backup)) return;
        if (!_confirm.Confirm($"Delete the {backup.Scope} PATH backup from {backup.TimestampLabel}?", "Delete backup", "Delete backup", destructive: true))
            return;
        IsSaving = true;
        try
        {
            if (await SaveBackupsAsync(Backups.Where(b => b != backup).ToList()))
                _status.Set("Backup deleted.");
            else
                _status.Set("Could not delete the backup. It is still in the list.", StatusKind.Warning);
        }
        finally { IsSaving = false; }
    }

    [RelayCommand]
    private void CopyRawPath()
    {
        if (ClipboardService.TrySetText(RawPath))
            _status.Set("PATH copied to the clipboard.", StatusKind.Success);
        else
            _status.Set("Could not copy PATH (clipboard is busy). Try again.", StatusKind.Warning);
    }

    [RelayCommand]
    private void RelaunchAsAdmin() => _permissions.RequestElevation(_status);

    private void ReplaceBackups(IEnumerable<PathBackup> history)
    {
        Backups.Clear();
        foreach (var backup in history) Backups.Add(backup);
        OnPropertyChanged(nameof(HasBackups));
    }

    private async Task<bool> SaveBackupsAsync(List<PathBackup> history)
    {
        if (!await _storage.SaveAsync(_settingsPath, new PathEditorSettings { Backups = history })) return false;
        ReplaceBackups(history);
        return true;
    }

    private void MarkDirty()
    {
        if (!_loading) IsDirty = true;
    }

    private void RefreshEntryCommands()
    {
        RemoveSelectedEntryCommand.NotifyCanExecuteChanged();
        MoveSelectedUpCommand.NotifyCanExecuteChanged();
        MoveSelectedDownCommand.NotifyCanExecuteChanged();
    }

    private void RaiseCounts()
    {
        OnPropertyChanged(nameof(EntryCount));
        OnPropertyChanged(nameof(MissingCount));
        OnPropertyChanged(nameof(DuplicateCount));
        OnPropertyChanged(nameof(RawPath));
        OnPropertyChanged(nameof(HasEntries));
    }

    private void ReplaceEntries(IEnumerable<string> values)
    {
        ClearEntries();
        foreach (var value in values) AddTrackedEntry(new PathEntry { Value = value });
        SelectedEntry = Entries.FirstOrDefault();
        ValidateDuplicates();
        RefreshEntryCommands();
    }

    private void AddTrackedEntry(PathEntry entry)
    {
        entry.PropertyChanged += OnEntryPropertyChanged;
        Entries.Add(entry);
    }

    private void ClearEntries()
    {
        foreach (var entry in Entries)
            entry.PropertyChanged -= OnEntryPropertyChanged;
        Entries.Clear();
        SelectedEntry = null;
    }

    private void OnEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PathEntry.Value)) return;
        if (sender is PathEntry entry)
        {
            entry.IsValidated = false;
            entry.IsMissing = false;
        }
        MarkDirty();
        ValidateDuplicates();
    }

    private void ValidateDuplicates()
    {
        var flags = PathLogic.FlagDuplicates(Entries.Select(e => e.Value));
        for (var i = 0; i < flags.Length && i < Entries.Count; i++)
            Entries[i].IsDuplicate = flags[i];
        RaiseCounts();
    }
}
