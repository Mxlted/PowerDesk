using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.MonitorDesk.Models;
using PowerDesk.Modules.MonitorDesk.Services;
using System.IO;
using Microsoft.Win32;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace PowerDesk.Modules.MonitorDesk.ViewModels;

public sealed partial class MonitorDeskViewModel : ObservableObject
{
    private readonly ILogger _log;
    private readonly JsonStorageService _storage;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly DisplayLayoutService _displayLayout;
    private readonly string _settingsPath;
    private MonitorDeskSettings _settings = new();
    private bool _settingsLoaded;
    private bool _stopped;
    internal string? NotificationWarning { get; private set; }
    private bool _refreshPending;
    private IReadOnlyList<MonitorLayoutDisplay>? _previous;
    private bool _recovery;
    private MonitorLayoutPlan? _presetPlan;
    private MonitorLayoutPlan? _positionPlan;
    private MonitorLayoutPlan? _restorePlan;

    /// <summary>Confirmation prompt used before destructive actions; replaceable for tests.</summary>
    internal IConfirmationService Confirmation { get; set; } = new ConfirmationService();

    public ObservableCollection<MonitorInfo> Monitors { get; } = new();
    public ObservableCollection<MonitorLayoutPreset> LayoutPresets { get; } = new();

    [ObservableProperty]
    private MonitorInfo? _selectedMonitor;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveLayoutCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportLayoutCommand))]
    [NotifyPropertyChangedFor(nameof(IsSelectedLayoutActive))]
    private MonitorLayoutPreset? _selectedLayout;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    private DateTime? _lastRefresh;
    [ObservableProperty] private string _newLayoutName = string.Empty;
    [ObservableProperty] private string _editX = string.Empty;
    [ObservableProperty] private string _editY = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplySelectedMonitorPositionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyLayoutCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestorePreviousCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveLayoutCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveCurrentLayoutCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isBusy;

    /// <summary>Validation or apply problem shown inline; empty when there is nothing to report.</summary>
    [ObservableProperty] private string _layoutWarning = string.Empty;
    [ObservableProperty] private string _readWarning = string.Empty;

    public int MonitorCount => Monitors.Count;
    public int LayoutCount => LayoutPresets.Count;
    public bool HasMonitors => Monitors.Count > 0;
    public string EmptyMessage => LastRefresh is null ? "Display information unavailable." : "No displays detected. Refresh to scan again.";
    public bool HasLayouts => LayoutPresets.Count > 0;
    public int VirtualX => MonitorLayoutLogic.VirtualBounds(Monitors).X;
    public int VirtualY => MonitorLayoutLogic.VirtualBounds(Monitors).Y;
    public int VirtualWidth => MonitorLayoutLogic.VirtualBounds(Monitors).Width;
    public int VirtualHeight => MonitorLayoutLogic.VirtualBounds(Monitors).Height;
    public string VirtualBoundsLabel => Monitors.Count == 0 ? "-" : $"{VirtualWidth} x {VirtualHeight} @ {VirtualX},{VirtualY}";
    public string? LayoutPreview => _presetPlan?.Preview;
    public MonitorTile[]? CurrentMap { get; private set; }
    public MonitorTile[]? ProposedMap { get; private set; }
    public string? PositionPreview => _positionPlan?.Preview;
    public string? RestorePreview => _restorePlan?.Preview;
    public bool IsSelectedLayoutActive => SelectedLayout is not null && MonitorLayoutLogic.LayoutMatches(SelectedLayout, Monitors);

    public MonitorDeskViewModel(ILogger log, JsonStorageService storage, StatusService status, RecentActionsService recent)
        : this(log, storage, status, recent, new WindowsDisplayApi(), PathService.ModuleSettingsFile("MonitorDesk"))
    {
    }

    internal MonitorDeskViewModel(ILogger log, JsonStorageService storage, StatusService status, RecentActionsService recent,
        IDisplayApi api, string settingsPath)
    {
        _log = log;
        _storage = storage;
        _status = status;
        _recent = recent;
        _displayLayout = new DisplayLayoutService(api);
        _settingsPath = settingsPath;
    }

    public async Task InitializeAsync()
    {
        _settings = await _storage.LoadAsync(_settingsPath, () => new MonitorDeskSettings(),
            s => s.LayoutPresets.All(p => p is not null && p.Displays.All(d => d is not null)));
        if (_stopped) return;

        LayoutPresets.Clear();
        foreach (var preset in _settings.LayoutPresets)
        {
            MonitorLayoutLogic.NormalizeDisplayNumbers(preset);
            LayoutPresets.Add(preset);
        }
        _settingsLoaded = true;
        RefreshCore(announce: false);
        SelectedLayout = LayoutPresets.FirstOrDefault(MatchesCurrentDisplays) ?? LayoutPresets.FirstOrDefault();
        RaiseLayoutCounts();

        // Follow the OS: plugging a monitor in, changing resolution in Windows Settings or another
        // tool re-arranging displays should update the grid without a manual Refresh.
        try { SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged; }
        catch (Exception ex)
        {
            NotificationWarning = "Display notifications unavailable. Use Refresh to check for changes.";
            _log.Warn($"MonitorDesk: display change notifications unavailable: {ex.Message}");
        }
    }

    /// <summary>Only saves when the settings were actually loaded, so a failed load cannot wipe saved layouts.</summary>
    public async Task ShutdownAsync(bool persist = true)
    {
        _stopped = true;
        try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        if (persist && _settingsLoaded) await SaveAsync();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // Raised on the SystemEvents thread; the collections must be touched on the dispatcher.
        UiDispatcher.Post(() =>
        {
            if (_stopped) return;
            if (IsBusy) _refreshPending = true;
            else RefreshCore(announce: false);
        });
    }

    private bool CanRefresh() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    public void Refresh()
    {
        if (!IsBusy) RefreshCore(announce: true);
    }

    private void RefreshCore(bool announce, IReadOnlyList<MonitorInfo>? readback = null)
    {
        var selected = SelectedMonitor;
        var x = EditX;
        var y = EditY;
        IReadOnlyList<MonitorInfo> fresh;
        try
        {
            fresh = readback is null || _refreshPending ? _displayLayout.Read() : readback;
            LastRefresh = DateTime.Now;
            ReadWarning = MonitorLayoutLogic.DeviceProblem(fresh.Select(m => m.DeviceName)) ?? string.Empty;
            if (announce)
            {
                if (!_recovery) LayoutWarning = string.Empty;
                if (ReadWarning.Length != 0) _status.Set(ReadWarning, StatusKind.Warning);
                else _status.Set($"MonitorDesk refreshed {fresh.Count} display(s).", StatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            _log.Error("MonitorDesk refresh", ex);
            fresh = [];
            LastRefresh = null;
            ReadWarning = $"Could not read displays. {ex.Message} Refresh to try again.";
            if (announce) _status.Set(ReadWarning, StatusKind.Error);
        }

        _refreshPending = false;
        SelectedMonitor = null;
        Monitors.Clear();
        foreach (var monitor in fresh) Monitors.Add(monitor);
        var same = Monitors.FirstOrDefault(m => string.Equals(m.DeviceName, selected?.DeviceName, StringComparison.OrdinalIgnoreCase));
        SelectedMonitor = same ?? Monitors.FirstOrDefault(m => m.IsPrimary) ?? Monitors.FirstOrDefault();
        if (same is not null && selected is not null && selected.X == same.X && selected.Y == same.Y && selected.IsPrimary == same.IsPrimary)
        {
            EditX = x;
            EditY = y;
        }
        RaiseCounts();
        UpdateLayoutPreview();
        _restorePlan = _previous is null || LastRefresh is null ? null : MonitorLayoutPlan.ForRestore(_previous, Monitors, _recovery);
        OnPropertyChanged(nameof(RestorePreview));
        RestorePreviousCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedMonitorChanged(MonitorInfo? value)
    {
        EditX = value?.X.ToString() ?? string.Empty;
        EditY = value?.Y.ToString() ?? string.Empty;
        UpdatePositionPreview();
    }

    partial void OnEditXChanged(string value) => UpdatePositionPreview();
    partial void OnEditYChanged(string value) => UpdatePositionPreview();
    partial void OnSelectedLayoutChanged(MonitorLayoutPreset? value) => UpdateLayoutPreview();

    private void UpdatePositionPreview()
    {
        _positionPlan = SelectedMonitor is null ? null : MonitorLayoutPlan.ForPosition(SelectedMonitor, EditX, EditY, Monitors);
        OnPropertyChanged(nameof(PositionPreview));
        ApplySelectedMonitorPositionCommand.NotifyCanExecuteChanged();
    }

    private void UpdateLayoutPreview()
    {
        _presetPlan = SelectedLayout is null || LastRefresh is null ? null : MonitorLayoutPlan.ForPreset(SelectedLayout, Monitors);
        (CurrentMap, ProposedMap) = _presetPlan is { CanApply: true }
            ? MonitorLayoutLogic.PreviewMaps(Monitors, _presetPlan.Target)
            : (null, null);
        OnPropertyChanged(nameof(CurrentMap));
        OnPropertyChanged(nameof(ProposedMap));
        OnPropertyChanged(nameof(LayoutPreview));
        ApplyLayoutCommand.NotifyCanExecuteChanged();
    }

    private void RaiseCounts()
    {
        OnPropertyChanged(nameof(MonitorCount));
        OnPropertyChanged(nameof(HasMonitors));
        OnPropertyChanged(nameof(VirtualX));
        OnPropertyChanged(nameof(VirtualY));
        OnPropertyChanged(nameof(VirtualWidth));
        OnPropertyChanged(nameof(VirtualHeight));
        OnPropertyChanged(nameof(VirtualBoundsLabel));
        OnPropertyChanged(nameof(IsSelectedLayoutActive));
        SaveCurrentLayoutCommand.NotifyCanExecuteChanged();
    }

    private void RaiseLayoutCounts()
    {
        OnPropertyChanged(nameof(LayoutCount));
        OnPropertyChanged(nameof(HasLayouts));
        OnPropertyChanged(nameof(IsSelectedLayoutActive));
    }

    [RelayCommand]
    private void CopySummary()
    {
        if (Monitors.Count == 0)
        {
            _status.Set("No displays to copy.", StatusKind.Warning);
            return;
        }

        var lines = Monitors.Select(m => $"{m.DisplayLabel} | {m.DeviceName} | {m.PrimaryLabel} | {m.BoundsLabel} | work {m.WorkAreaLabel} | {m.BitsPerPixel} bpp");
        if (ClipboardService.TrySetText(string.Join(Environment.NewLine, lines)))
        {
            _recent.Add("MonitorDesk", $"Copied {Monitors.Count} monitor record(s).");
            _status.Set("Monitor summary copied.", StatusKind.Success);
        }
        else
        {
            _status.Set("Could not copy monitor summary (clipboard busy).", StatusKind.Warning);
        }
    }

    private bool CanSaveCurrentLayout() => !IsBusy && Monitors.Count > 0 && ReadWarning.Length == 0;

    [RelayCommand(CanExecute = nameof(CanSaveCurrentLayout))]
    private async Task SaveCurrentLayoutAsync()
    {
        if (!CanSaveCurrentLayout())
        {
            _status.Set("Refresh monitors before saving a layout.", StatusKind.Warning);
            return;
        }

        var name = MonitorLayoutLogic.UniqueLayoutName(NewLayoutName, LayoutPresets.Select(p => p.Name), DateTime.Now);

        var preset = new MonitorLayoutPreset
        {
            Name = name,
            CreatedAt = DateTime.Now,
            Displays = MonitorLayoutLogic.BuildTargetLayout(Monitors, []),
        };

        LayoutPresets.Insert(0, preset);
        SelectedLayout = preset;
        NewLayoutName = string.Empty;
        RaiseLayoutCounts();
        if (!await SaveAsync()) return;
        _recent.Add("MonitorDesk", $"Saved layout {preset.Name}.");
        _status.Set($"Monitor layout \"{preset.Name}\" saved.", StatusKind.Success);
    }

    private bool CanApplySelectedMonitorPosition() => !IsBusy && _positionPlan?.CanApply == true;

    [RelayCommand(CanExecute = nameof(CanApplySelectedMonitorPosition))]
    private Task ApplySelectedMonitorPositionAsync()
        => RunApplyAsync(_positionPlan, "Apply display position", $"Move {SelectedMonitor?.DisplayLabel} to {EditX},{EditY}?",
            $"Moved {SelectedMonitor?.DisplayLabel} to {EditX},{EditY}.");

    private bool CanApplyLayout() => !IsBusy && _presetPlan?.CanApply == true;

    [RelayCommand(CanExecute = nameof(CanApplyLayout))]
    private Task ApplyLayoutAsync()
        => RunApplyAsync(_presetPlan, "Apply monitor layout", $"Apply layout \"{SelectedLayout}\"?",
            $"Applied layout \"{SelectedLayout}\".");

    private bool CanRestorePrevious() => !IsBusy && _restorePlan?.CanApply == true;

    [RelayCommand(CanExecute = nameof(CanRestorePrevious))]
    private Task RestorePreviousAsync()
        => RunApplyAsync(_restorePlan, "Restore previous layout", "Restore the layout from before the last change?",
            "Restored the previous monitor layout.", restore: true);

    private bool CanRemoveLayout(MonitorLayoutPreset? preset) => !IsBusy && (preset ?? SelectedLayout) is not null;

    [RelayCommand(CanExecute = nameof(CanRemoveLayout))]
    private async Task RemoveLayoutAsync(MonitorLayoutPreset? preset)
    {
        preset ??= SelectedLayout;
        if (IsBusy || preset is null) return;

        if (!Confirmation.Confirm($"Remove saved layout \"{preset.Name}\"?", "Remove layout", "Remove layout", destructive: true))
            return;

        var index = LayoutPresets.IndexOf(preset);
        LayoutPresets.Remove(preset);
        if (ReferenceEquals(SelectedLayout, preset) || SelectedLayout is null)
        {
            SelectedLayout = LayoutPresets.FirstOrDefault(MatchesCurrentDisplays)
                ?? (LayoutPresets.Count == 0 ? null : LayoutPresets[Math.Clamp(index, 0, LayoutPresets.Count - 1)]);
        }
        RaiseLayoutCounts();
        if (!await SaveAsync()) return;
        _recent.Add("MonitorDesk", $"Removed layout {preset.Name}.");
        _status.Set($"Monitor layout \"{preset.Name}\" removed.", StatusKind.Info);
    }

    private bool CanExportLayout(MonitorLayoutPreset? preset) => (preset ?? SelectedLayout) is not null;

    [RelayCommand(CanExecute = nameof(CanExportLayout))]
    private void ExportLayout(MonitorLayoutPreset? preset)
    {
        preset ??= SelectedLayout;
        if (preset is null)
        {
            _status.Set("Choose a saved layout first.", StatusKind.Warning);
            return;
        }
        try
        {
            var dlg = new SaveFileDialog
            {
                Title = "Export monitor layout",
                FileName = MonitorLayoutLogic.ExportFileName(preset.Name),
                Filter = "Monitor layout (*.json)|*.json|All files|*.*",
                AddExtension = true,
            };
            if (dlg.ShowDialog() != true) return;
            File.WriteAllText(dlg.FileName, MonitorLayoutLogic.SerializeLayouts([preset]));
            _recent.Add("MonitorDesk", $"Exported layout {preset.Name}.");
            _status.Set($"Layout \"{preset.Name}\" exported to {Path.GetFileName(dlg.FileName)}.", StatusKind.Success);
        }
        catch (Exception ex)
        {
            _log.Error("MonitorDesk export layout", ex);
            _status.Set($"Could not export the layout: {ex.Message}", StatusKind.Error);
        }
    }

    [RelayCommand]
    private async Task ImportLayoutAsync()
    {
        string[] files;
        try
        {
            var dlg = new OpenFileDialog
            {
                Title = "Import monitor layout",
                Filter = "Monitor layout (*.json)|*.json|All files|*.*",
                Multiselect = true,
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() != true) return;
            files = dlg.FileNames;
        }
        catch (Exception ex)
        {
            _log.Error("MonitorDesk import layout (picker)", ex);
            _status.Set("Could not open the file picker.", StatusKind.Warning);
            return;
        }
        await ImportLayoutsFromPathsAsync(files);
    }

    /// <summary>
    /// Imports layouts from dropped/picked JSON files. Names are made unique, nothing is applied to the
    /// displays, and the first imported layout becomes the selection. Never throws.
    /// </summary>
    public async Task ImportLayoutsFromPathsAsync(IEnumerable<string>? paths)
    {
        if (IsBusy) return;
        var candidates = (paths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0) return;

        var imported = new List<MonitorLayoutPreset>();
        var problems = new List<string>();
        foreach (var path in candidates)
        {
            try
            {
                if (!File.Exists(path))
                {
                    problems.Add(Directory.Exists(path) ? $"{Path.GetFileName(path)} is a folder" : $"{Path.GetFileName(path)} does not exist");
                    continue;
                }
                var info = new FileInfo(path);
                if (info.Length > MonitorLayoutLogic.MaxImportBytes)
                {
                    problems.Add($"{info.Name} is too large to be a layout file");
                    continue;
                }
                if (!MonitorLayoutLogic.TryParseLayoutFile(File.ReadAllText(path), out var layouts, out var error))
                {
                    problems.Add($"{info.Name}: {error}");
                    continue;
                }
                foreach (var layout in layouts)
                {
                    layout.Name = MonitorLayoutLogic.UniqueLayoutName(layout.Name, LayoutPresets.Select(p => p.Name), DateTime.Now);
                    LayoutPresets.Insert(0, layout);
                    imported.Add(layout);
                }
            }
            catch (Exception ex)
            {
                _log.Error($"MonitorDesk import layout: {path}", ex);
                problems.Add($"{Path.GetFileName(path)} could not be read");
            }
        }

        if (imported.Count > 0)
        {
            SelectedLayout = imported[0];
            RaiseLayoutCounts();
            if (!await SaveAsync()) return;
            _recent.Add("MonitorDesk", imported.Count == 1
                ? $"Imported layout {imported[0].Name}."
                : $"Imported {imported.Count} layouts.");
        }

        var summary = imported.Count switch
        {
            0 => "No layouts were imported.",
            1 => $"Imported layout \"{imported[0].Name}\". Review the layout before applying.",
            _ => $"Imported {imported.Count} layouts.",
        };
        if (problems.Count > 0) summary += $" {string.Join(" ", problems.Select(p => p.TrimEnd('.') + "."))}";
        _status.Set(summary, imported.Count == 0 ? StatusKind.Warning : problems.Count > 0 ? StatusKind.Warning : StatusKind.Success);
    }

    [RelayCommand]
    private void OpenDisplaySettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:display") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error("Open display settings", ex);
            _status.Set("Could not open Windows display settings.", StatusKind.Warning);
        }
    }

    private async Task RunApplyAsync(MonitorLayoutPlan? plan, string title, string question, string success, bool restore = false)
    {
        if (IsBusy || plan is not { CanApply: true }) return;
        var before = MonitorLayoutLogic.BuildTargetLayout(Monitors, []);
        IsBusy = true;
        try
        {
            if (!Confirmation.Confirm($"{question}\n\n{plan.Preview}", title, restore ? "Restore layout" : "Apply"))
            {
                _status.Set("Display change cancelled.");
                return;
            }

            var result = await Task.Run(() => _displayLayout.ApplyPositions(before, plan.Target));
            if (result.Outcome == LayoutOutcome.Applied)
            {
                _previous = restore ? null : before;
                _recovery = false;
                LayoutWarning = string.Empty;
                _recent.Add("MonitorDesk", success);
                _status.Set(success, StatusKind.Success);
            }
            else
            {
                if (result.Outcome is LayoutOutcome.RecoveryRequired or LayoutOutcome.RestartRequired)
                {
                    if (!restore) _previous = before;
                    _recovery = true;
                }
                LayoutWarning = result.Message;
                _log.Warn($"MonitorDesk: {result.Message}");
                _status.Set(result.Message, result.Outcome == LayoutOutcome.RestartRequired ? StatusKind.Warning : StatusKind.Error);
            }
            RefreshCore(announce: false, result.Readback);
        }
        catch (Exception ex)
        {
            _log.Error("MonitorDesk apply", ex);
            LayoutWarning = $"Display change interrupted. {ex.Message} Check Display settings.";
            _status.Set(LayoutWarning, StatusKind.Error);
            _refreshPending = true;
        }
        finally
        {
            IsBusy = false;
            if (_refreshPending) RefreshCore(announce: false);
        }
    }

    private async Task<bool> SaveAsync()
    {
        _settings.LayoutPresets = LayoutPresets.ToList();
        if (_settingsLoaded && await _storage.SaveAsync(_settingsPath, _settings)) return true;
        _status.Set("Layout changes are in memory only. PowerDesk could not save them.", StatusKind.Warning);
        return false;
    }

    private bool MatchesCurrentDisplays(MonitorLayoutPreset preset)
        => MonitorLayoutLogic.LayoutMatches(preset, Monitors);
}
