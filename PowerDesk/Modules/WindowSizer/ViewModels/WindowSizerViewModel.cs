using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using Application = System.Windows.Application;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Models;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.WindowSizer.Models;
using PowerDesk.Modules.WindowSizer.Services;

namespace PowerDesk.Modules.WindowSizer.ViewModels;

public sealed partial class WindowSizerViewModel : ObservableObject
{
    private readonly ILogger _log;
    private readonly JsonStorageService _storage;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly WindowService _windows;
    private readonly HotkeyService _hotkeys;
    private readonly AppSettings _appSettings;
    private readonly DispatcherTimer _refreshTimer;
    private readonly string _settingsPath;

    private bool _initialized;
    private bool _shutdown;
    private bool _shellVisible;
    private bool _pageVisible;
    private bool CanRefresh => _initialized && !_shutdown && _shellVisible && _pageVisible;
    private Task _refreshTask = Task.CompletedTask;
    private CancellationTokenSource? _scan;
    private bool _refreshQueued;
    private bool _selectionExpired;

    public ObservableCollection<WindowInfo> Windows { get; } = new();
    public ObservableCollection<SizePreset> SizePresets { get; } = new();
    public ObservableCollection<LayoutPreset> LayoutPresets { get; } = new();
    public ObservableCollection<HotkeyBinding> Hotkeys { get; } = new();

    public WindowSizerSettings Settings { get; private set; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(CanEditGeometry), nameof(SelectionHint))]
    [NotifyCanExecuteChangedFor(nameof(ApplyGeometryCommand), nameof(ClearSelectionCommand),
        nameof(BringToFrontCommand), nameof(PinTopCommand), nameof(UnpinTopCommand), nameof(CenterCommand),
        nameof(SnapLeftCommand), nameof(SnapRightCommand), nameof(SnapTopCommand), nameof(SnapBottomCommand),
        nameof(MaximizeCommand), nameof(RestoreWindowCommand), nameof(NextMonitorCommand),
        nameof(ApplySizePresetCommand), nameof(ApplyLayoutCommand), nameof(CaptureLayoutCommand))]
    private WindowInfo? _selectedWindow;

    [ObservableProperty] private int _editX;
    [ObservableProperty] private int _editY;
    [ObservableProperty] private int _editWidth = 1280;
    [ObservableProperty] private int _editHeight = 720;
    [ObservableProperty] private string _newPresetName = string.Empty;
    [ObservableProperty] private int _newPresetWidth = 1280;
    [ObservableProperty] private int _newPresetHeight = 720;
    [ObservableProperty] private int _autoRefreshSeconds = 2;
    [ObservableProperty] private SizePreset? _selectedSizePreset;
    [ObservableProperty] private LayoutPreset? _selectedLayoutPreset;
    [ObservableProperty] private string _newLayoutName = string.Empty;
    [ObservableProperty] private HotkeyBinding? _selectedHotkey;

    /// <summary>True while a window enumeration is running on the background thread.</summary>
    [ObservableProperty] private bool _isBusy;

    /// <summary>True when the last refresh found nothing to manage (drives the empty-state message).</summary>
    [ObservableProperty] private bool _isWindowListEmpty = true;

    /// <summary>Human-readable summary of the OS-level hotkey state, e.g. "6 of 6 active".</summary>
    [ObservableProperty] private string _hotkeyStatusText = "Not registered";

    /// <summary>Non-empty when some hotkeys could not be registered or hotkeys are globally off.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHotkeyWarning))]
    private string _hotkeyWarning = string.Empty;

    [ObservableProperty] private string? _refreshWarning;
    [ObservableProperty] public partial int? LastWindowCount { get; private set; }
    public bool HasSelection => SelectedWindow is not null;
    private bool CanManageSelection => SelectedWindow is { CanIdentify: true };
    private bool CanApplyLayout => SelectedWindow is null ? !_selectionExpired : CanManageSelection;
    public bool CanEditGeometry => SelectedWindow is { IsMinimized: false, CanIdentify: true };
    public string SelectionHint => SelectedWindow switch
    {
        null when _selectionExpired => "The previous window is unavailable. Select a window to continue.",
        null => "Pick a window from the list below.",
        { CanIdentify: false } => "PowerDesk couldn’t verify the owner. Refresh before trying again.",
        { IsMinimized: true } => "Restore this window to edit or capture its position.",
        _ => SelectedWindow.Title,
    };
    public bool HasHotkeyWarning => !string.IsNullOrEmpty(HotkeyWarning);
    internal string? RegistrationWarning => _appSettings.GlobalHotkeysEnabled && HasHotkeyWarning ? HotkeyWarning : null;
    public int ActiveHotkeyCount => _hotkeys.ActiveCount;

    public bool IsSizePresetListEmpty => SizePresets.Count == 0;
    public bool IsLayoutListEmpty => LayoutPresets.Count == 0;
    public bool IsHotkeyListEmpty => Hotkeys.Count == 0;

    public WindowSizerViewModel(
        ILogger log,
        JsonStorageService storage,
        StatusService status,
        RecentActionsService recent,
        IconService icons,
        AppSettings appSettings)
        : this(log, storage, status, recent, appSettings, new Win32WindowApi(icons),
               new Win32HotkeyHost(log), PathService.ModuleSettingsFile("WindowSizer")) { }

    internal WindowSizerViewModel(ILogger log, JsonStorageService storage, StatusService status,
        RecentActionsService recent, AppSettings appSettings, IWindowApi windows, IHotkeyHost hotkeys, string settingsPath)
    {
        _log = log;
        _storage = storage;
        _status = status;
        _recent = recent;
        _appSettings = appSettings;
        _windows = new WindowService(windows);
        _hotkeys = new HotkeyService(log, hotkeys);
        _hotkeys.HotkeyPressed += OnHotkeyPressed;
        _settingsPath = settingsPath;

        // Application.Current is null under unit tests; fall back to the thread's dispatcher like UiDispatcher does.
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _refreshTimer.Tick += (_, _) => QueueRefresh();

        SizePresets.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsSizePresetListEmpty));
        LayoutPresets.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsLayoutListEmpty));
        Hotkeys.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsHotkeyListEmpty));
    }

    public async Task InitializeAsync()
    {
        var loaded = await _storage.LoadAsync(_settingsPath, () => new WindowSizerSettings(),
            s => s.SizePresets.All(p => p is not null)
              && s.LayoutPresets.All(p => p is not null)
              && s.Hotkeys.All(h => h is not null));
        if (_shutdown) return;
        Settings = WindowSizerLogic.Sanitize(loaded);

        SizePresets.Clear();
        foreach (var p in Settings.SizePresets) SizePresets.Add(p);
        LayoutPresets.Clear();
        foreach (var p in Settings.LayoutPresets) LayoutPresets.Add(p);
        Hotkeys.Clear();
        foreach (var h in Settings.Hotkeys) Hotkeys.Add(h);
        AutoRefreshSeconds = Settings.AutoRefreshSeconds;
        _initialized = true;

        RefreshHotkeyRegistrations();

        ApplyAutoRefresh();
        await RefreshAsync();
    }

    internal void Stop()
    {
        if (_shutdown) return;
        _shutdown = true;
        StopRefresh();
        try
        {
            _hotkeys.HotkeyPressed -= OnHotkeyPressed;
            _hotkeys.Dispose();
        }
        catch (Exception ex) { _log.Warn($"WindowSizer hotkey shutdown: {ex.Message}"); }
    }

    public async Task ShutdownAsync(bool persist = true)
    {
        if (_shutdown) return;
        Stop();
        if (persist && _initialized) await SaveAsync();
    }

    private async Task<bool> SaveAsync()
    {
        Settings.SizePresets = SizePresets.ToList();
        Settings.LayoutPresets = LayoutPresets.ToList();
        Settings.Hotkeys = Hotkeys.ToList();
        Settings.AutoRefreshSeconds = AutoRefreshSeconds;
        if (_initialized && await _storage.SaveAsync(_settingsPath, Settings)) return true;
        _status.Set("WindowSizer changes are in memory only. PowerDesk could not save them.", StatusKind.Warning);
        return false;
    }

    /// <summary>Fire-and-forget save that can never surface as an unobserved exception.</summary>
    private void SaveInBackground()
    {
        _ = SaveAsync().ContinueWith(t => _log.Error("WindowSizer settings save", t.Exception),
                                     TaskContinuationOptions.OnlyOnFaulted);
    }

    partial void OnSelectedWindowChanged(WindowInfo? value)
    {
        if (value is null) return;
        _selectionExpired = false;
        UpdateEditor(value);
    }

    private void UpdateEditor(WindowInfo value)
    {
        if (value.IsMinimized) return;
        EditX = value.X;
        EditY = value.Y;
        EditWidth = value.Width;
        EditHeight = value.Height;
    }

    partial void OnAutoRefreshSecondsChanged(int value)
    {
        ApplyAutoRefresh();
        if (_initialized && !_shutdown) SaveInBackground();
    }

    private void ApplyAutoRefresh()
    {
        _refreshTimer.Stop();
        if (!CanRefresh || AutoRefreshSeconds <= 0) return;
        _refreshTimer.Interval = TimeSpan.FromSeconds(AutoRefreshSeconds);
        _refreshTimer.Start();
    }

    public void OnShellVisibilityChanged(bool visible) => UpdateVisibility(visible, _pageVisible);
    public void OnPageVisibilityChanged(bool visible) => UpdateVisibility(_shellVisible, visible);

    private void UpdateVisibility(bool shell, bool page)
    {
        bool wasVisible = CanRefresh;
        _shellVisible = shell;
        _pageVisible = page;
        if (wasVisible == CanRefresh) return;
        if (!CanRefresh) StopRefresh();
        else
        {
            ApplyAutoRefresh();
            QueueRefresh();
        }
    }

    private void StopRefresh()
    {
        _refreshTimer.Stop();
        _refreshQueued = false;
        _scan?.Cancel();
        IsBusy = false;
    }

    // Coalesce ticks and clicks. Only an explicit refresh shows the progress bar.
    private void QueueRefresh() => _ = RefreshCoreAsync(showBusy: false);

    [RelayCommand]
    public Task RefreshAsync() => RefreshCoreAsync(showBusy: true);

    private Task RefreshCoreAsync(bool showBusy)
    {
        if (!CanRefresh) return Task.CompletedTask;
        if (showBusy) IsBusy = true;
        if (!_refreshTask.IsCompleted) _refreshQueued = true;
        else _refreshTask = RefreshLoopAsync();
        return _refreshTask;
    }

    private async Task RefreshLoopAsync()
    {
        do
        {
            _refreshQueued = false;
            using var scan = new CancellationTokenSource();
            _scan = scan;
            try
            {
                var current = await Task.Run(() => _windows.EnumerateWindows(scan.Token), scan.Token);
                if (!scan.IsCancellationRequested && CanRefresh)
                {
                    MergeWindows(current);
                    LastWindowCount = Windows.Count;
                    RefreshWarning = null;
                }
            }
            catch (Exception) when (scan.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _log.Error("WindowSizer refresh", ex);
                MergeWindows([]);
                LastWindowCount = null;
                IsWindowListEmpty = false;
                RefreshWarning = "Couldn’t read the window list. Choose Refresh to try again.";
            }
            finally { _scan = null; }
        } while (_refreshQueued && CanRefresh);
        IsBusy = false;
    }

    private void MergeWindows(List<WindowInfo> current)
    {
        var pending = new Dictionary<IntPtr, WindowInfo>();
        foreach (var w in current) pending[w.Handle] = w;

        for (int i = Windows.Count - 1; i >= 0; i--)
        {
            var row = Windows[i];
            if (!pending.TryGetValue(row.Handle, out var fresh) || !WindowSizerLogic.SameWindow(row, fresh))
            {
                if (SelectedWindow == row) ExpireSelection();
                Windows.RemoveAt(i);
                continue;
            }
            pending.Remove(row.Handle);

            // Follow external moves until the user starts editing the numbers.
            bool updateEditor = SelectedWindow == row && (row.IsMinimized ||
                (EditX, EditY, EditWidth, EditHeight) == (row.X, row.Y, row.Width, row.Height));
            row.Title = fresh.Title;
            row.X = fresh.X; row.Y = fresh.Y;
            row.Width = fresh.Width; row.Height = fresh.Height;
            row.IsTopmost = fresh.IsTopmost; row.Monitor = fresh.Monitor;
            row.IsMinimized = fresh.IsMinimized; row.IsMaximized = fresh.IsMaximized;
            row.Icon ??= fresh.Icon;
            if (SelectedWindow == row)
            {
                if (updateEditor) UpdateEditor(row);
                OnPropertyChanged(nameof(SelectionHint));
                OnPropertyChanged(nameof(CanEditGeometry));
                ApplyGeometryCommand.NotifyCanExecuteChanged();
                CaptureLayoutCommand.NotifyCanExecuteChanged();
            }
        }
        foreach (var w in pending.Values) Windows.Add(w);
        IsWindowListEmpty = Windows.Count == 0;
    }

    // ---------- selection actions ----------

    private void RunSelected(Func<WindowInfo, WindowOutcome> action, string message, string? recent = null)
    {
        if (SelectedWindow is not { } w) { _status.Set("Select a window first.", StatusKind.Warning); return; }
        RunAction(w, action, message, recent is null ? null : $"{recent}: {w.Title}");
    }

    private void RunAction(WindowInfo target, Func<WindowInfo, WindowOutcome> action, string success, string? recent)
    {
        if (_shutdown) return;
        WindowOutcome result;
        try { result = action(target); }
        catch (Exception ex)
        {
            _log.Error("WindowSizer action", ex);
            result = WindowOutcome.Refused;
        }

        if (result == WindowOutcome.Success)
        {
            if (recent is not null) _recent.Add("WindowSizer", recent);
            _status.Set(success, StatusKind.Success);
        }
        else if (result == WindowOutcome.Unavailable) TargetUnavailable(target);
        else
        {
            var reason = result switch
            {
                WindowOutcome.Minimized => "Restore the window before editing its position.",
                WindowOutcome.NoOtherMonitor => "Only one monitor is connected.",
                WindowOutcome.BoundsMismatch => "The window didn’t reach the requested size or position. Check its current bounds.",
                _ => "Windows couldn’t complete the action. The window may be elevated or unresponsive.",
            };
            _status.Set(reason, StatusKind.Warning);
        }
        _scan?.Cancel();
        QueueRefresh();
    }

    private void TargetUnavailable(WindowInfo target)
    {
        if (SelectedWindow == target || (SelectedWindow is null && Windows.Contains(target))) ExpireSelection();
        _status.Set("The window closed, changed owners or could not be verified. Select it again.", StatusKind.Warning);
    }

    private void ExpireSelection()
    {
        // Losing the row is different from deliberately clearing it to use a layout's process match.
        _selectionExpired = true;
        SelectedWindow = null;
        OnPropertyChanged(nameof(SelectionHint));
        ApplyLayoutCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ClearSelection() => SelectedWindow = null;

    [RelayCommand(CanExecute = nameof(CanEditGeometry))]
    private void ApplyGeometry()
    {
        if (EditWidth < WindowSizerLogic.MinWindowSize || EditHeight < WindowSizerLogic.MinWindowSize)
        {
            _status.Set($"Width and height must be {WindowSizerLogic.MinWindowSize} or larger.", StatusKind.Warning);
            return;
        }
        RunSelected(w => _windows.MoveAndResize(w, EditX, EditY, EditWidth, EditHeight, allowMinimized: false),
            "Window resized.", $"Resize to {EditWidth}×{EditHeight} @ {EditX},{EditY}");
    }

    [RelayCommand(CanExecute = nameof(CanManageSelection))]
    private void BringToFront() => RunSelected(_windows.BringToFront, "Window brought to front.");

    [RelayCommand(CanExecute = nameof(CanManageSelection))]
    private void PinTop() => RunSelected(w => _windows.SetTopmost(w, true), "Window pinned on top.", "Pinned topmost");

    [RelayCommand(CanExecute = nameof(CanManageSelection))]
    private void UnpinTop() => RunSelected(w => _windows.SetTopmost(w, false), "Window unpinned.", "Unpinned");

    [RelayCommand(CanExecute = nameof(CanManageSelection))]
    private void Center() => RunSelected(_windows.Center, "Window centered.", "Centered");

    [RelayCommand(CanExecute = nameof(CanManageSelection))] private void SnapLeft()   => SnapSelected(WindowService.SnapEdge.Left,   "Snapped left.");
    [RelayCommand(CanExecute = nameof(CanManageSelection))] private void SnapRight()  => SnapSelected(WindowService.SnapEdge.Right,  "Snapped right.");
    [RelayCommand(CanExecute = nameof(CanManageSelection))] private void SnapTop()    => SnapSelected(WindowService.SnapEdge.Top,    "Snapped top.");
    [RelayCommand(CanExecute = nameof(CanManageSelection))] private void SnapBottom() => SnapSelected(WindowService.SnapEdge.Bottom, "Snapped bottom.");

    private void SnapSelected(WindowService.SnapEdge edge, string message) =>
        RunSelected(w => _windows.Snap(w, edge), message, $"Snap {edge.ToString().ToLowerInvariant()}");

    [RelayCommand(CanExecute = nameof(CanManageSelection))]
    private void Maximize() => RunSelected(_windows.Maximize, "Window maximized.");

    [RelayCommand(CanExecute = nameof(CanManageSelection))]
    private void RestoreWindow() => RunSelected(_windows.Restore, "Window restored.");

    [RelayCommand(CanExecute = nameof(CanManageSelection))]
    private void NextMonitor() => RunSelected(_windows.MoveToNextMonitor, "Moved to next monitor.", "Next monitor");

    // ---------- size presets ----------

    [RelayCommand(CanExecute = nameof(CanManageSelection))]
    private void ApplySizePreset(SizePreset? preset)
    {
        preset ??= SelectedSizePreset;
        if (preset is null) { _status.Set("Pick a size preset.", StatusKind.Warning); return; }
        RunSelected(w => _windows.Resize(w, preset.Width, preset.Height), $"Applied {preset}.", $"Preset: {preset}");
    }

    [RelayCommand]
    private async Task AddSizePresetAsync()
    {
        if (NewPresetWidth < WindowSizerLogic.MinWindowSize || NewPresetHeight < WindowSizerLogic.MinWindowSize)
        {
            _status.Set($"Width and height must be {WindowSizerLogic.MinWindowSize} or larger.", StatusKind.Warning);
            return;
        }
        if (WindowSizerLogic.IsDuplicateSizePreset(SizePresets, NewPresetWidth, NewPresetHeight))
        {
            _status.Set($"A {NewPresetWidth} × {NewPresetHeight} preset already exists.", StatusKind.Warning);
            return;
        }
        var name = WindowSizerLogic.ResolvePresetName(NewPresetName, NewPresetWidth, NewPresetHeight);
        var preset = new SizePreset { Name = name, Width = NewPresetWidth, Height = NewPresetHeight };
        SizePresets.Add(preset);
        SelectedSizePreset = preset;
        NewPresetName = string.Empty;
        if (!await SaveAsync()) return;
        _status.Set("Preset added.", StatusKind.Success);
    }

    [RelayCommand]
    private async Task RemoveSizePresetAsync(SizePreset? preset)
    {
        preset ??= SelectedSizePreset;
        if (preset is null) { _status.Set("Pick a size preset to remove.", StatusKind.Warning); return; }
        if (!SizePresets.Remove(preset)) return;
        if (SelectedSizePreset == preset) SelectedSizePreset = null;
        if (!await SaveAsync()) return;
        _status.Set("Preset removed.", StatusKind.Info);
    }

    [RelayCommand]
    private async Task ResetSizePresetsAsync()
    {
        SizePresets.Clear();
        SelectedSizePreset = null;
        foreach (var p in WindowSizerSettings.DefaultSizePresets()) SizePresets.Add(p);
        if (!await SaveAsync()) return;
        _status.Set("Size presets reset.", StatusKind.Info);
    }

    // ---------- layouts ----------

    [RelayCommand(CanExecute = nameof(CanEditGeometry))]
    private async Task CaptureLayoutAsync()
    {
        if (_shutdown || SelectedWindow is not { } selected) return;
        var w = _windows.Current(selected);
        if (w is null)
        {
            TargetUnavailable(selected);
            QueueRefresh();
            return;
        }
        if (w.IsMinimized || w.Width < WindowSizerLogic.MinWindowSize || w.Height < WindowSizerLogic.MinWindowSize)
        {
            _status.Set("That window is minimized or too small to capture.", StatusKind.Warning);
            QueueRefresh();
            return;
        }

        var name = string.IsNullOrWhiteSpace(NewLayoutName) ? w.Title : NewLayoutName.Trim();
        var preset = new LayoutPreset
        {
            Name = name,
            X = w.X, Y = w.Y, Width = w.Width, Height = w.Height,
            TargetProcessName = w.ProcessName,
        };
        LayoutPresets.Add(preset);
        RefreshLayoutHotkeys();
        SelectedLayoutPreset = preset;
        NewLayoutName = string.Empty;
        if (!await SaveAsync()) return;
        _status.Set("Layout captured.", StatusKind.Success);
    }

    [RelayCommand(CanExecute = nameof(CanApplyLayout))]
    private void ApplyLayout(LayoutPreset? preset)
    {
        preset ??= SelectedLayoutPreset;
        if (preset is null) { _status.Set("Pick a layout.", StatusKind.Warning); return; }
        if (_selectionExpired)
        {
            _status.Set("Select a window again before applying this layout.", StatusKind.Warning);
            return;
        }

        var target = WindowSizerLogic.ResolveLayoutTarget(preset, SelectedWindow, Windows);
        if (target is null)
        {
            _status.Set(string.IsNullOrEmpty(preset.TargetProcessName)
                ? "Select a window to apply this layout to."
                : $"Select a window. This layout needs exactly one open window from \"{preset.TargetProcessName}\" to choose automatically.", StatusKind.Warning);
            return;
        }
        RunAction(target, w => ApplyLayoutTo(w, preset), $"Applied layout {preset.Name}.", $"Layout: {preset.Name} → {target.Title}");
    }

    [RelayCommand]
    private async Task RemoveLayoutAsync(LayoutPreset? preset)
    {
        preset ??= SelectedLayoutPreset;
        if (preset is null) { _status.Set("Pick a layout to remove.", StatusKind.Warning); return; }
        if (!LayoutPresets.Remove(preset)) return;
        if (SelectedLayoutPreset == preset) SelectedLayoutPreset = null;
        RefreshLayoutHotkeys();
        if (!await SaveAsync()) return;
        _status.Set("Layout removed.", StatusKind.Info);
    }

    // ---------- hotkeys ----------

    public async Task AddHotkeyAsync(HotkeyBinding binding)
    {
        if (binding is null || binding.VirtualKey == 0 || WindowSizerLogic.NormalizeModifiers(binding.Modifiers) == 0)
        {
            _status.Set("A hotkey needs at least one modifier and a key.", StatusKind.Warning);
            return;
        }
        if (FindConflict(binding) is { } existing)
        {
            _status.Set($"{binding.DisplayText} is already assigned to {existing.ActionLabel}.", StatusKind.Warning);
            return;
        }
        Hotkeys.Add(binding);
        SelectedHotkey = binding;
        RefreshHotkeyRegistrations();
        if (!await SaveAsync()) return;
        if (!HasHotkeyWarning) _status.Set($"Hotkey added: {binding.DisplayText} → {binding.ActionLabel}", StatusKind.Success);
    }

    /// <summary>Flip Enabled, persist, and rewire registrations so the OS-level hotkey actually goes away.</summary>
    public async Task SetHotkeyEnabledAsync(HotkeyBinding binding, bool enabled)
    {
        if (_shutdown || !Hotkeys.Contains(binding) || binding.Enabled == enabled) return;
        binding.Enabled = enabled;
        RefreshHotkeyRegistrations();
        if (!await SaveAsync()) return;
        if (!HasHotkeyWarning)
            _status.Set(enabled ? $"Hotkey enabled: {binding.ActionLabel}" : $"Hotkey disabled: {binding.ActionLabel}",
                        StatusKind.Info);
    }

    private HotkeyBinding? FindConflict(HotkeyBinding candidate) =>
        Hotkeys.FirstOrDefault(h => WindowSizerLogic.SameChord(h, candidate));

    [RelayCommand]
    private async Task RemoveHotkeyAsync(HotkeyBinding? binding)
    {
        binding ??= SelectedHotkey;
        if (binding is null) { _status.Set("Pick a hotkey to remove.", StatusKind.Warning); return; }
        if (!Hotkeys.Remove(binding)) return;
        if (SelectedHotkey == binding) SelectedHotkey = null;
        RefreshHotkeyRegistrations();
        if (!await SaveAsync()) return;
        _status.Set($"Hotkey removed: {binding.DisplayText}", StatusKind.Info);
    }

    private void RefreshLayoutHotkeys()
    {
        if (Hotkeys.Any(h => h.Action == HotkeyAction.ApplyLayoutPreset)) RefreshHotkeyRegistrations();
    }

    public void RefreshHotkeyRegistrations()
    {
        if (_shutdown || !_initialized) return;
        try
        {
            if (!_appSettings.GlobalHotkeysEnabled)
            {
                _hotkeys.UnregisterAll();
                foreach (var b in Hotkeys) b.RegistrationStatus = b.Enabled ? "Off in Settings" : "Disabled";
                HotkeyStatusText = "Off";
                HotkeyWarning = "Global hotkeys are turned off in Settings.";
                return;
            }

            var result = _hotkeys.RegisterAll(Hotkeys, LayoutPresets);
            HotkeyStatusText = $"{result.Registered} of {Hotkeys.Count(h => h.Enabled)} active";
            var errors = result.Failures.ToDictionary(f => f.Binding, f => f.Reason);
            foreach (var b in Hotkeys)
                b.RegistrationStatus = b.Enabled ? errors.GetValueOrDefault(b, "Active") : "Disabled";
            if (result.Failures.Count == 0)
            {
                HotkeyWarning = string.Empty;
                return;
            }

            var first = result.Failures[0];
            HotkeyWarning = $"{first.Binding.DisplayText}: {first.Reason.TrimEnd('.')}. " +
                "Check each binding below. Resolve conflicts and choose Re-apply.";
            _status.Set($"{HotkeyStatusText}. Check WindowSizer → Hotkeys for details.", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            _log.Error("Hotkey registration", ex);
            HotkeyStatusText = $"{ActiveHotkeyCount} active";
            foreach (var b in Hotkeys.Where(b => b.Enabled)) b.RegistrationStatus = "Registration uncertain";
            HotkeyWarning = "Hotkeys could not be registered. See logs.";
            _status.Set(HotkeyWarning, StatusKind.Error);
        }
        finally { OnPropertyChanged(nameof(ActiveHotkeyCount)); }
    }

    private WindowOutcome ApplyLayoutTo(WindowInfo w, LayoutPreset p) =>
        _windows.MoveAndResize(w, p.X, p.Y, p.Width, p.Height);

    private void OnHotkeyPressed(object? sender, HotkeyBinding b)
    {
        if (_shutdown || !_appSettings.GlobalHotkeysEnabled || !b.Enabled) return;
        if (_windows.Foreground() is not { } fg) return;
        RunAction(fg, w => b.Action switch
        {
            HotkeyAction.SnapLeft   => _windows.Snap(w, WindowService.SnapEdge.Left),
            HotkeyAction.SnapRight  => _windows.Snap(w, WindowService.SnapEdge.Right),
            HotkeyAction.SnapTop    => _windows.Snap(w, WindowService.SnapEdge.Top),
            HotkeyAction.SnapBottom => _windows.Snap(w, WindowService.SnapEdge.Bottom),
            HotkeyAction.Center     => _windows.Center(w),
            HotkeyAction.Maximize   => _windows.Maximize(w),
            HotkeyAction.ApplyLayoutPreset when WindowSizerLogic.FindLayoutByName(LayoutPresets, b.LayoutPresetName) is { } preset
                => ApplyLayoutTo(w, preset),
            _ => WindowOutcome.Refused,
        }, $"Hotkey applied: {b.ActionLabel}.", $"Hotkey: {b.ActionLabel} ({b.DisplayText})");
    }

    /// <summary>Snap the current foreground window left or right. Used by the tray menu.</summary>
    public void InvokeForegroundSnap(bool left)
    {
        if (_shutdown) return;
        if (_windows.Foreground() is not { } fg)
        {
            _status.Set("No verified foreground window to snap.", StatusKind.Warning);
            return;
        }
        RunAction(fg, w => _windows.Snap(w, left ? WindowService.SnapEdge.Left : WindowService.SnapEdge.Right),
            "Foreground window snapped.", $"Tray snap {(left ? "left" : "right")}: foreground window");
    }
}
