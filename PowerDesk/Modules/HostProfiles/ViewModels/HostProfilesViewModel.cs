using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.HostProfiles.Models;
using PowerDesk.Modules.HostProfiles.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace PowerDesk.Modules.HostProfiles.ViewModels;

public sealed partial class HostProfilesViewModel : ObservableObject
{
    private readonly ILogger _log;
    private readonly JsonStorageService _storage;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly PermissionService _permissions;
    private readonly IConfirmationService _confirm;
    private readonly HostsFileService _hostsFile;
    private readonly Func<bool> _flushDns;
    private readonly string _settingsPath;
    private HostsSnapshot? _loadedHosts;
    private HostsPreview? _preview;
    private HostProfilesSettings _settings = new();
    private bool _settingsLoaded;

    public ObservableCollection<HostProfile> Profiles { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveSelectedProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplySelectedProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportSelectedProfileCommand))]
    private HostProfile? _selectedProfile;

    [ObservableProperty] private string _currentHosts = string.Empty;
    [ObservableProperty] private string _currentHostsSummary = string.Empty;
    [ObservableProperty] private string _selectedProfileSummary = string.Empty;
    [ObservableProperty] private string _newProfileName = string.Empty;
    [ObservableProperty] private DateTime? _lastLoaded;
    [ObservableProperty] private string? _reloadNotice;

    public string ChangeSummary => _preview?.Summary ?? (SelectedProfile is null
        ? "Select a profile to review changes." : "Reload hosts to compare this profile.");
    public string ChangeDetails => _preview?.Details ?? string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplySelectedProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoadCurrentHostsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveCurrentAsProfileCommand))]
    private bool _isApplying;

    public bool IsAdmin { get; }
    public int ProfileCount => Profiles.Count;
    public bool HasProfiles => Profiles.Count > 0;
    public string HostsPath => _hostsFile.HostsPath;
    public string BackupsFolder { get; }

    public HostProfilesViewModel(
        ILogger log,
        JsonStorageService storage,
        StatusService status,
        RecentActionsService recent,
        PermissionService permissions,
        IConfirmationService confirm)
        : this(log, storage, status, recent, permissions, confirm, new HostsFileService(),
            PathService.ModuleDir("HostProfiles"), permissions.IsAdministrator, HostsFileService.FlushDns)
    {
    }

    internal HostProfilesViewModel(
        ILogger log,
        JsonStorageService storage,
        StatusService status,
        RecentActionsService recent,
        PermissionService permissions,
        IConfirmationService confirm,
        HostsFileService hostsFile,
        string moduleDirectory,
        bool isAdmin,
        Func<bool> flushDns)
    {
        _log = log;
        _storage = storage;
        _status = status;
        _recent = recent;
        _permissions = permissions;
        _confirm = confirm;
        _hostsFile = hostsFile;
        _flushDns = flushDns;
        IsAdmin = isAdmin;
        BackupsFolder = moduleDirectory;
        _settingsPath = Path.Combine(moduleDirectory, "settings.json");
    }

    public async Task InitializeAsync()
    {
        _settings = await _storage.LoadAsync(_settingsPath, () => new HostProfilesSettings(),
            s => s.Profiles.All(p => p is not null));
        Profiles.Clear();
        foreach (var profile in _settings.Profiles) Profiles.Add(profile);
        SelectedProfile = Profiles.FirstOrDefault();
        _settingsLoaded = true;
        LoadHosts(announce: false);
        NotifyProfilesChanged();
    }

    /// <summary>Only saves when the settings were actually loaded, so a failed load cannot wipe saved profiles.</summary>
    public async Task ShutdownAsync()
    {
        if (_settingsLoaded) await SaveAsync();
    }

    private async Task<bool> SaveAsync(bool announceFailure = true)
    {
        _settings.Profiles = Profiles.ToList();
        if (_settingsLoaded && await _storage.SaveAsync(_settingsPath, _settings)) return true;
        if (announceFailure)
            _status.Set("Profile changes are in memory only. PowerDesk could not save them.", StatusKind.Warning);
        return false;
    }

    private bool CanLoad => !IsApplying;

    [RelayCommand(CanExecute = nameof(CanLoad))]
    private void LoadCurrentHosts()
    {
        if (!IsApplying) LoadHosts(announce: true);
    }

    private void LoadHosts(bool announce, string? applied = null)
    {
        try
        {
            var snapshot = _hostsFile.Read();
            if (applied is not null && !snapshot.Matches(HostProfilesLogic.EncodeForWrite(applied)))
            {
                SetSource(null, "The hosts file changed again after apply. Choose Reload hosts (F5) to review it.");
                return;
            }
            SetSource(snapshot);
            if (announce)
                _status.Set(snapshot.Bytes is null ? "No hosts file exists yet." : "Hosts file loaded.", StatusKind.Success);
        }
        catch (Exception ex)
        {
            _log.Error("Load hosts file", ex);
            SetSource(null, "Could not read the hosts file. Check access and choose Reload hosts (F5).");
            if (announce) _status.Set(ReloadNotice!, StatusKind.Error);
        }
    }

    private void SetSource(HostsSnapshot? source, string? notice = null)
    {
        _loadedHosts = source;
        ReloadNotice = notice;
        CurrentHosts = source?.Content ?? string.Empty;
        CurrentHostsSummary = source is null ? "Reload required"
            : source.Bytes is null ? "No hosts file on disk" : HostProfilesLogic.Summarize(CurrentHosts).Label;
        LastLoaded = source is null ? null : DateTime.Now;
        UpdatePreview();
        SaveCurrentAsProfileCommand.NotifyCanExecuteChanged();
    }

    private bool CanSnapshot => !IsApplying && _loadedHosts?.Bytes is not null;

    [RelayCommand(CanExecute = nameof(CanSnapshot))]
    private async Task SaveCurrentAsProfileAsync()
    {
        if (!CanSnapshot) return;
        var name = ResolveNewProfileName($"Hosts {DateTime.Now:yyyy-MM-dd HHmm}");
        if (name is null) return;

        var profile = new HostProfile { Name = name, Content = CurrentHosts, UpdatedAt = DateTime.Now };
        AddProfile(profile);
        if (!await SaveAsync()) return;
        _status.Set($"Saved current hosts as '{name}'.", StatusKind.Success);
    }

    [RelayCommand]
    private async Task AddBlankProfileAsync()
    {
        var name = ResolveNewProfileName("New hosts profile");
        if (name is null) return;

        var profile = new HostProfile { Name = name, Content = DefaultHostsContent(), UpdatedAt = DateTime.Now };
        AddProfile(profile);
        if (!await SaveAsync()) return;
        _status.Set($"Created '{name}'. Edit it and press Save.", StatusKind.Info);
    }

    /// <summary>
    /// A typed name must be unique; an auto-generated fallback is made unique automatically.
    /// Returns null (after reporting) when the typed name is rejected.
    /// </summary>
    private string? ResolveNewProfileName(string fallback)
    {
        var existing = Profiles.Select(p => p.Name);
        if (string.IsNullOrWhiteSpace(NewProfileName))
            return HostProfilesLogic.MakeUniqueName(fallback, existing);

        var error = HostProfilesLogic.ValidateProfileName(NewProfileName, existing);
        if (error is not null)
        {
            _status.Set(error, StatusKind.Warning);
            return null;
        }
        return NewProfileName.Trim();
    }

    private void AddProfile(HostProfile profile)
    {
        Profiles.Insert(0, profile);
        SelectedProfile = profile;
        NewProfileName = string.Empty;
        NotifyProfilesChanged();
    }

    [RelayCommand]
    private async Task ImportProfileAsync()
    {
        string[] files;
        try
        {
            var dlg = new OpenFileDialog
            {
                Title = "Import hosts file(s) as profiles",
                Filter = "Hosts files|hosts;*.hosts;*.txt|All files|*.*",
                Multiselect = true,
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() != true) return;
            files = dlg.FileNames;
        }
        catch (Exception ex)
        {
            _log.Error("Import hosts profile (picker)", ex);
            _status.Set("Could not open the file picker.", StatusKind.Warning);
            return;
        }
        await ImportProfilesFromPathsAsync(files);
    }

    /// <summary>
    /// Creates one profile per dropped/picked hosts-style text file. The profile is named after the
    /// file (made unique) and the typed "new profile name" is used for a single import when set.
    /// Nothing touches the Windows hosts file. Never throws.
    /// </summary>
    public async Task ImportProfilesFromPathsAsync(IEnumerable<string>? paths)
    {
        if (IsApplying) return;
        var candidates = (paths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0) return;

        var imported = new List<string>();
        var skipped = new List<string>();
        var typedName = candidates.Count == 1 ? NewProfileName : string.Empty;

        foreach (var path in candidates)
        {
            try
            {
                if (Directory.Exists(path)) { skipped.Add($"{Path.GetFileName(path)} is a folder"); continue; }
                if (!File.Exists(path)) { skipped.Add($"{Path.GetFileName(path)} does not exist"); continue; }
                var info = new FileInfo(path);
                if (info.Length > HostProfilesLogic.MaxImportBytes)
                {
                    skipped.Add($"{info.Name} is too large to be a hosts file");
                    continue;
                }

                var content = HostProfilesLogic.Decode(File.ReadAllBytes(path));
                string name;
                if (!string.IsNullOrWhiteSpace(typedName))
                {
                    var error = HostProfilesLogic.ValidateProfileName(typedName, Profiles.Select(p => p.Name));
                    if (error is not null) { _status.Set(error, StatusKind.Warning); return; }
                    name = typedName.Trim();
                }
                else
                {
                    name = HostProfilesLogic.MakeUniqueName(HostProfilesLogic.ProfileNameFromPath(path), Profiles.Select(p => p.Name));
                }

                AddProfile(new HostProfile { Name = name, Content = content, UpdatedAt = DateTime.Now });
                imported.Add(name);
            }
            catch (Exception ex)
            {
                _log.Error($"Import hosts profile: {path}", ex);
                skipped.Add($"{Path.GetFileName(path)} could not be read");
            }
        }

        if (imported.Count > 0)
        {
            if (!await SaveAsync()) return;
            _recent.Add("HostProfiles", imported.Count == 1
                ? $"Imported hosts profile: {imported[0]}"
                : $"Imported {imported.Count} hosts profiles.");
        }

        var summary = imported.Count switch
        {
            0 => "Nothing was imported.",
            1 => $"Imported '{imported[0]}'. Review it and press Apply when ready.",
            _ => $"Imported {imported.Count} profiles.",
        };
        if (skipped.Count > 0) summary += $" Skipped: {string.Join("; ", skipped)}.";
        _status.Set(summary, imported.Count == 0 ? StatusKind.Warning : skipped.Count > 0 ? StatusKind.Warning : StatusKind.Success);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ExportSelectedProfile()
    {
        var profile = SelectedProfile;
        if (profile is null)
        {
            _status.Set("Select a hosts profile first.", StatusKind.Warning);
            return;
        }
        try
        {
            var dlg = new SaveFileDialog
            {
                Title = "Export hosts profile",
                FileName = HostProfilesLogic.ExportFileName(profile.Name),
                Filter = "Text files (*.txt)|*.txt|All files|*.*",
                AddExtension = true,
            };
            if (dlg.ShowDialog() == true) ExportProfile(profile, dlg.FileName);
        }
        catch (Exception ex)
        {
            _log.Error("Export hosts profile (picker)", ex);
            _status.Set("Could not open the file picker.", StatusKind.Warning);
        }
    }

    internal void ExportProfile(HostProfile profile, string path)
    {
        try
        {
            var exported = _hostsFile.Export(path, profile.Content);
            if (exported is null)
            {
                _status.Set("Choose another export location. Use Apply to change the hosts file.", StatusKind.Warning);
                return;
            }
            _recent.Add("HostProfiles", $"Exported hosts profile: {profile.Name}");
            _status.Set($"Exported '{profile.Name}' to {Path.GetFileName(exported)}.", StatusKind.Success);
        }
        catch (Exception ex)
        {
            _log.Error("Export hosts profile", ex);
            _status.Set($"Could not export the profile: {ex.Message}", StatusKind.Error);
        }
    }

    [RelayCommand]
    private void OpenBackupsFolder()
    {
        try
        {
            var folder = BackupsFolder;
            Directory.CreateDirectory(folder);
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _log.Error("Open hosts backups folder", ex);
            _status.Set("Could not open the backups folder.", StatusKind.Warning);
        }
    }

    private bool HasSelection => SelectedProfile is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteSelectedProfileAsync()
    {
        var profile = SelectedProfile;
        if (profile is null) return;
        if (!_confirm.Confirm($"Delete hosts profile '{profile.Name}'?\n\nThis does not change the Windows hosts file.", "Delete hosts profile", "Delete profile", destructive: true))
            return;

        var index = Profiles.IndexOf(profile);
        Profiles.Remove(profile);
        SelectedProfile = Profiles.Count == 0 ? null : Profiles[Math.Clamp(index, 0, Profiles.Count - 1)];
        NotifyProfilesChanged();
        if (!await SaveAsync()) return;
        _status.Set($"Deleted '{profile.Name}'.", StatusKind.Info);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task SaveSelectedProfileAsync()
    {
        var profile = SelectedProfile;
        if (profile is null)
        {
            _status.Set("Select a hosts profile first.", StatusKind.Warning);
            return;
        }

        var error = HostProfilesLogic.ValidateProfileName(profile.Name, Profiles.Where(p => !ReferenceEquals(p, profile)).Select(p => p.Name));
        if (error is not null)
        {
            _status.Set(error, StatusKind.Warning);
            return;
        }

        profile.Name = profile.Name.Trim();
        profile.UpdatedAt = DateTime.Now;
        if (!await SaveAsync()) return;
        _status.Set($"Profile '{profile.Name}' saved.", StatusKind.Success);
    }

    private bool CanApply => IsAdmin && !IsApplying && _preview is { HasChanges: true };

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplySelectedProfileAsync()
    {
        if (IsApplying) return;
        var profile = SelectedProfile;
        if (profile is null)
        {
            _status.Set("Select a hosts profile first.", StatusKind.Warning);
            return;
        }
        if (!IsAdmin)
        {
            _status.Set("Administrator privileges are required to apply a hosts profile.", StatusKind.Warning);
            return;
        }

        if (_loadedHosts is not { } source || _preview is not { HasChanges: true } preview)
        {
            _status.Set(ReloadNotice ?? ChangeSummary, ReloadNotice is null ? StatusKind.Info : StatusKind.Warning);
            return;
        }

        var name = profile.Name;
        var content = HostProfilesLogic.NormalizeForWrite(profile.Content);
        var summary = HostProfilesLogic.Summarize(content);
        var warning = summary.Invalid > 0
            ? "\nWindows may ignore invalid lines."
            : string.Empty;
        var backupNote = source.Bytes is null ? "There is no previous file to back up."
            : "PowerDesk will back up the original file first.";
        if (!_confirm.Confirm(
                $"Apply '{name}' to the Windows hosts file?\n\n{preview.Summary}\n" +
                $"Current file · {CurrentHostsSummary}\nAfter apply · {summary.Label}{warning}\n\n{backupNote}",
                "Apply hosts profile", "Apply profile", destructive: true))
            return;

        IsApplying = true;
        try
        {
            var result = await TryWriteHostsAsync(source, content);
            if (result is null) return;

            // The write has committed. Later failures must not report that the file was unchanged.
            _recent.Add("HostProfiles", $"Applied hosts profile: {name}");
            profile.UpdatedAt = DateTime.Now;
            var warnings = new List<string>();
            if (!result.ReadOnlyRestored) warnings.Add("Could not restore the read-only attribute.");
            if (!await Task.Run(TryFlushDns)) warnings.Add("DNS cache could not be flushed.");
            LoadHosts(announce: false, applied: content);
            if (ReloadNotice is not null) warnings.Add(ReloadNotice);
            if (!await SaveAsync(announceFailure: false)) warnings.Add("Profile changes are in memory only.");

            var backup = result.BackupPath is null ? "No previous hosts file existed." : $"Backed up to {Path.GetFileName(result.BackupPath)}.";
            var outcome = warnings.Count == 0 ? "DNS cache flushed." : string.Join(" ", warnings);
            _status.Set($"Hosts profile applied. {outcome} {backup}", warnings.Count == 0 ? StatusKind.Success : StatusKind.Warning);
        }
        finally { IsApplying = false; }
    }

    private async Task<HostsWriteResult?> TryWriteHostsAsync(HostsSnapshot source, string content)
    {
        try
        {
            return await Task.Run(() => _hostsFile.WriteWithBackup(source, content, BackupsFolder, DateTime.Now));
        }
        catch (HostsChangedException)
        {
            SetSource(null, "The hosts file changed outside PowerDesk. Choose Reload hosts (F5) to compare it with your edits.");
            _status.Set(ReloadNotice!, StatusKind.Warning);
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.Error("Apply hosts profile (access denied)", ex);
            _status.Set("Access denied. Check permissions on the hosts file and backups folder.", StatusKind.Error);
        }
        catch (IOException ex)
        {
            _log.Error("Apply hosts profile (I/O)", ex);
            _status.Set($"Could not apply the hosts profile. {ex.Message}", StatusKind.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Apply hosts profile", ex);
            _status.Set("Could not write the hosts file. See logs.", StatusKind.Error);
        }
        return null;
    }

    private bool TryFlushDns()
    {
        try { return _flushDns(); }
        catch (Exception ex)
        {
            _log.Error("Flush DNS after applying hosts", ex);
            return false;
        }
    }

    [RelayCommand]
    private void CopyHostsPath()
    {
        if (ClipboardService.TrySetText(HostsPath))
            _status.Set("Hosts path copied.", StatusKind.Success);
        else
            _status.Set("Could not copy hosts path (clipboard is busy). Try again.", StatusKind.Warning);
    }

    [RelayCommand]
    private void RelaunchAsAdmin() => _permissions.RequestElevation(_status);

    partial void OnSelectedProfileChanged(HostProfile? oldValue, HostProfile? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnSelectedProfileContentChanged;
        if (newValue is not null) newValue.PropertyChanged += OnSelectedProfileContentChanged;
        UpdateSelectedSummary();
    }

    private void OnSelectedProfileContentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(HostProfile.Content)) UpdateSelectedSummary();
    }

    private void UpdateSelectedSummary()
    {
        SelectedProfileSummary = SelectedProfile is null
            ? string.Empty
            : HostProfilesLogic.Summarize(HostProfilesLogic.NormalizeForWrite(SelectedProfile.Content)).Label;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        _preview = SelectedProfile is not null && _loadedHosts is not null
            ? HostProfilesLogic.Preview(_loadedHosts, SelectedProfile.Content) : null;
        OnPropertyChanged(nameof(ChangeSummary));
        OnPropertyChanged(nameof(ChangeDetails));
        ApplySelectedProfileCommand.NotifyCanExecuteChanged();
    }

    private void NotifyProfilesChanged()
    {
        OnPropertyChanged(nameof(ProfileCount));
        OnPropertyChanged(nameof(HasProfiles));
    }

    private static string DefaultHostsContent() =>
        "# Hosts profile managed by PowerDesk.\r\n# Format: <IP address> <hostname> [alias...]   # comment\r\n\r\n127.0.0.1 localhost\r\n::1 localhost\r\n";
}
