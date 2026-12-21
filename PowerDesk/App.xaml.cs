using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Models;
using PowerDesk.Core.Navigation;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Core.Theming;
using PowerDesk.Modules.ColorPicker;
using PowerDesk.Modules.DnsDesk;
using PowerDesk.Modules.FileLockFinder;
using PowerDesk.Modules.HashDesk;
using PowerDesk.Modules.HostProfiles;
using PowerDesk.Modules.MonitorDesk;
using PowerDesk.Modules.PathEditor;
using PowerDesk.Modules.StartupPilot;
using PowerDesk.Modules.WindowSizer;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace PowerDesk;

public partial class App : Application
{
    public static App Instance => (App)Current;

    public ILogger Logger { get; } = new FileLogger();
    public JsonStorageService Storage { get; private set; } = null!;
    public ThemeService ThemeService { get; } = new();
    public PermissionService Permissions { get; } = new();
    public StatusService Status { get; } = new();
    public RecentActionsService RecentActions { get; } = new();
    public IconService Icons { get; private set; } = null!;
    public IConfirmationService Confirm { get; } = new ConfirmationService();
    public ModuleRegistry Modules { get; } = new();
    public AppSettings Settings { get; private set; } = new();
    public TrayIconService Tray { get; private set; } = null!;

    public WindowSizerModule? WindowSizerModule { get; private set; }
    public StartupPilotModule? StartupPilotModule { get; private set; }

    public MainWindow? Shell { get; private set; }
    private bool _settingsLoaded;
    private bool _skipShutdownPersistence;
    private bool _activationPending;
    private bool _endingSession;
    private readonly SingleInstance _instance;
    private readonly AppLifetime _lifetime;
    internal ToolNavigation Navigation { get; private set; } = null!;
    internal bool CanHideInTray => Settings.MinimizeToTrayOnClose && Tray.IsAvailable && !_lifetime.IsStopping;
    internal const string TrayWarning = "Tray icon unavailable. Minimize uses the taskbar and closing exits PowerDesk.";
    public const string RelaunchArg = "--relaunched";

    public App()
    {
        _instance = new SingleInstance(@"Local\PowerDesk", Logger);
        _lifetime = new AppLifetime(Logger);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        var relaunched = e.Args.Contains(RelaunchArg, StringComparer.OrdinalIgnoreCase);
        var result = _instance.Acquire(relaunched ? TimeSpan.FromSeconds(8) : TimeSpan.Zero,
            () => Dispatcher.BeginInvoke(ShowShell));
        if (result != InstanceResult.Acquired)
        {
            if (result == InstanceResult.TimedOut)
                MessageBox.Show("PowerDesk is still closing. Wait for it to exit, then open it again.",
                    "Restart timed out", MessageBoxButton.OK, MessageBoxImage.Warning);
            else if (result == InstanceResult.Unavailable)
                MessageBox.Show("PowerDesk could not open another window. Check for a running copy or tray icon.",
                    "PowerDesk", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);
        _activationPending = relaunched;
        Permissions.RelaunchHandler = () => RelaunchSelf(elevated: true);
        Permissions.ShutdownHandler = () => Shell?.ForceClose();

        DispatcherUnhandledException += (_, args) =>
        {
            Logger.Error("UI exception (handled)", args.Exception);
            Status.Set("An unexpected error occurred. See logs for details.", StatusKind.Error);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Logger.Error("Domain exception", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Logger.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
        SessionEnding += (_, _) => PersistBeforeSessionEnds();

        try { await StartShellAsync(); }
        catch (Exception ex)
        {
            Logger.Error("PowerDesk startup failed", ex);
            if (_lifetime.IsStopping) return;
            MessageBox.Show("PowerDesk could not start. Check the PowerDesk log for details.", "PowerDesk",
                MessageBoxButton.OK, MessageBoxImage.Error);
            await StopAsync();
            Shutdown(1);
        }
    }

    private async Task StartShellAsync()
    {
        Logger.Info("PowerDesk starting.");

        Storage = new JsonStorageService(Logger);
        Icons = new IconService(Logger);

        Settings = await Storage.LoadAsync(PathService.SettingsFile, () => new AppSettings(),
            s => Enum.IsDefined(s.Theme));
        if (_lifetime.IsStopping) return;
        _settingsLoaded = true;
        ThemeService.Apply(Settings.Theme);

        var warnings = new List<string>();
        // A portable exe gets moved and renamed; keep the Run entry pointing at wherever we are now,
        // and let the saved preference follow whatever Task Manager / other tools did to the entry.
        try
        {
            if (StartupRegistration.Sync(Settings, Logger) && !await SaveSettingsAsync())
                warnings.Add("Could not save the Windows startup preference.");
        }
        catch (Exception ex)
        {
            Logger.Warn($"Startup registration sync: {ex.Message}");
            warnings.Add("Could not check the Windows startup entry. Check Settings.");
        }

        if (_lifetime.IsStopping) return;

        // Register feature modules. Add more here as the hub grows.
        WindowSizerModule = new WindowSizerModule(Logger, Storage, Status, RecentActions, Icons, Settings);
        StartupPilotModule = new StartupPilotModule(Logger, Storage, Status, RecentActions, Icons, Permissions, Confirm,
            () => StartupRegistration.RefreshPreferenceAsync(Settings, StartupRegistration.IsEnabled, SaveSettingsAsync));
        Modules.Register(WindowSizerModule);
        Modules.Register(StartupPilotModule);
        Modules.Register(new MonitorDeskModule(Logger, Storage, Status, RecentActions));
        Modules.Register(new DnsDeskModule(Logger, Status, RecentActions, Permissions, Confirm));
        Modules.Register(new HashDeskModule(Logger, Status, RecentActions));
        Modules.Register(new HostProfilesModule(Logger, Storage, Status, RecentActions, Permissions, Confirm));
        Modules.Register(new ColorPickerModule(Logger, Status));
        Modules.Register(new FileLockFinderModule(Logger, Status, RecentActions, Permissions, Confirm));
        Modules.Register(new PathEditorModule(Logger, Storage, Status, RecentActions, Permissions, Confirm));

        Navigation = new ToolNavigation(Modules.Modules);
        Tray = new TrayIconService(Logger);
        Tray.Initialize(Modules.Modules.Select(m => (m.Id, m.DisplayName)).ToList());
        Shell = new MainWindow();
        Shell.Closed += async (_, _) =>
        {
            await StopAsync();
            if (_endingSession) return;
            Logger.Info("PowerDesk exited.");
            Shutdown();
        };

        Tray.ShowRequested += (_, _) => ShowShell();
        Tray.ExitRequested += (_, _) => Shell.ForceClose();
        Tray.OpenModuleRequested += (_, id) => { ShowShell(); Shell.NavigateTo(id); };
        Tray.RescanStartupRequested += async (_, _) =>
        {
            if (CanRunTrayAction(StartupPilotModule.Id)) await StartupPilotModule.ViewModel.RescanAsync();
        };
        Tray.SnapForegroundLeftRequested += (_, _) =>
        {
            if (CanRunTrayAction(WindowSizerModule.Id)) WindowSizerModule.ViewModel.InvokeForegroundSnap(true);
        };
        Tray.SnapForegroundRightRequested += (_, _) =>
        {
            if (CanRunTrayAction(WindowSizerModule.Id)) WindowSizerModule.ViewModel.InvokeForegroundSnap(false);
        };

        if (_activationPending) ShowShell();
        else if (Settings.StartMinimized && CanHideInTray)
        {
            Shell.ShowInTaskbar = false;
            WindowSizerModule.ViewModel.OnShellVisibilityChanged(false);
            Tray.ShowBalloon("PowerDesk started in the tray", "Click the tray icon to open it.");
        }
        else
        {
            if (Settings.StartMinimized && !Settings.MinimizeToTrayOnClose) Shell.WindowState = WindowState.Minimized;
            Shell.Show();
        }

        const string loading = "Loading tools…";
        Status.Set(loading);
        await _lifetime.StartAsync(Navigation, Shell.CompleteToolStartup);
        if (_lifetime.IsStopping) return;

        if (Storage.ReadOnlyPaths.Count > 0)
        {
            foreach (var path in Storage.ReadOnlyPaths)
            {
                var moduleId = Path.GetDirectoryName(Path.GetRelativePath(PathService.ModulesDir, path));
                if (moduleId is not null) Navigation.Find(moduleId)?.MarkSettingsProtected();
            }
            var files = Storage.ReadOnlyPaths.Select(path => Path.GetRelativePath(PathService.Root, path));
            Shell.ShowSettingsWarning(string.Join(", ", files));
        }
        if (!Tray.IsAvailable) warnings.Add(TrayWarning);
        foreach (var group in Navigation.Tools.Where(t => t.StartupNote is not null).GroupBy(t => t.State))
        {
            var names = string.Join(", ", group.Select(t => t.Module.DisplayName));
            warnings.Add(group.Key == ToolState.Failed ? $"Could not start: {names}." : $"Startup warnings: {names}.");
        }
        if (warnings.Count > 0)
        {
            Status.Set(string.Join(" ", warnings), StatusKind.Warning);
            Logger.Warn("Startup completed with warnings. " + Status.Message);
        }
        else
        {
            if (Status.Message == loading) Status.Set("Ready");
            Logger.Info("All modules initialized.");
        }
    }

    private bool CanRunTrayAction(string id)
    {
        if (_lifetime.IsStopping || _skipShutdownPersistence) return false;
        if (Navigation.Find(id)?.CanOpen == true) return true;
        ShowShell();
        Shell?.NavigateTo(id);
        return false;
    }

    public void ShowShell()
    {
        if (_lifetime.IsStopping || _skipShutdownPersistence) return;
        if (Shell is null)
        {
            _activationPending = true;
            return;
        }
        Shell.ShowInTaskbar = true;
        if (!Shell.IsVisible) Shell.Show();
        if (Shell.WindowState == WindowState.Minimized) Shell.WindowState = WindowState.Normal;
        Shell.Activate();
        Shell.Topmost = true;
        Shell.Topmost = false;
        Shell.Focus();
    }

    internal ResetResult ResetData()
    {
        if (!_lifetime.StartupComplete || _lifetime.IsStopping || _skipShutdownPersistence)
            return new(ResetState.Blocked, "Wait for PowerDesk to finish starting before resetting data.");
        if (Modules.Modules.Any(m => m.IsApplyingChanges))
            return new(ResetState.Blocked, "Wait for tool changes to finish before resetting data.");

        var result = Storage.Reset(PathService.Root, StartupRegistration.RemoveForReset, StartupRegistration.HasRegistration);
        _skipShutdownPersistence = result.MustExit;
        if (result.Error is not null) Logger.Warn($"Reset: {result.Message} {result.Error.Message}");
        return result;
    }

    internal RelaunchResult RelaunchSelf(bool elevated)
        => _lifetime.IsStopping ? RelaunchResult.Failed : _instance.Relaunch(elevated, Process.Start);

    private Task StopAsync()
    {
        Tray?.Dispose();
        return _lifetime.StopAsync(_settingsLoaded && !_skipShutdownPersistence ? SaveSettingsAsync : null);
    }

    private void PersistBeforeSessionEnds()
    {
        if (_endingSession) return;
        _endingSession = true;
        try
        {
            if (!_lifetime.IsStopping && !_skipShutdownPersistence) Shell?.SavePlacement();
            var shutdown = StopAsync();
            // WPF shuts down the dispatcher when this event returns. Give all writes a
            // single bounded interval, including any already started by the Closed event.
            WaitWithPump(shutdown, TimeSpan.FromSeconds(2));
            if (!shutdown.IsCompleted) Logger.Warn("Windows session ended before all saves finished.");
        }
        catch (Exception ex) { Logger.Error("Session-end persistence", ex); }
    }

    /// <summary>Waits for a task on the UI thread while still dispatching messages, giving up after <paramref name="timeout"/>.</summary>
    internal static void WaitWithPump(Task task, TimeSpan timeout)
    {
        if (task.IsCompleted) { task.GetAwaiter().GetResult(); return; }
        var frame = new System.Windows.Threading.DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        var timer = new System.Windows.Threading.DispatcherTimer(
            timeout, System.Windows.Threading.DispatcherPriority.Send,
            (_, _) => frame.Continue = false,
            System.Windows.Threading.Dispatcher.CurrentDispatcher);
        timer.Start();
        try { System.Windows.Threading.Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        if (task.IsCompleted) task.GetAwaiter().GetResult();
    }

    public Task<bool> SaveSettingsAsync()
        => _settingsLoaded ? Storage.SaveAsync(PathService.SettingsFile, Settings) : Task.FromResult(false);

    protected override void OnExit(ExitEventArgs e)
    {
        Tray?.Dispose();
        WindowSizerModule?.ViewModel.Stop();
        _instance.Dispose();
        base.OnExit(e);
    }
}
