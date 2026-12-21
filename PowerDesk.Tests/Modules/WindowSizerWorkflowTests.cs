using System.IO;
using System.Windows.Interop;
using System.Windows.Threading;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Models;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.WindowSizer.Models;
using PowerDesk.Modules.WindowSizer.Services;
using PowerDesk.Modules.WindowSizer.ViewModels;
using static PowerDesk.Modules.WindowSizer.Services.NativeMethods;

namespace PowerDesk.Tests.Modules;

public sealed class WindowSizerWorkflowTests
{
    private sealed record Target
    {
        public int Pid { get; init; } = 101;
        public uint Thread { get; init; } = 12;
        public long Created { get; init; } = 123456789;
        public string Class { get; init; } = "Editor";
        public string Title { get; init; } = "Document";
        public int X { get; init; } = 90;
        public int Y { get; init; } = 40;
        public int Width { get; init; } = 640;
        public int Height { get; init; } = 480;
        public bool Minimized { get; init; }
        public bool Maximized { get; init; }
        public bool Topmost { get; init; }
        public WindowSizerLogic.FrameInsets Insets { get; init; } = new(7, 0, 7, 7);

        public WindowInfo Row(int handle = 55) => new()
        {
            Handle = handle, ProcessId = Pid, ThreadId = Thread, ProcessCreated = Created, WindowClass = Class,
            ProcessName = "editor", Title = Title, IsMinimized = Minimized, IsMaximized = Maximized,
            IsTopmost = Topmost, X = Minimized ? -32000 : X, Y = Minimized ? -32000 : Y, Width = Width, Height = Height,
            Insets = Insets, MonitorHandle = 1, WorkArea = new RECT(0, 0, 1920, 1040),
        };
    }

    private sealed class Fixture : IWindowApi, IHotkeyHost, ILogger, IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("PowerDeskTests-").FullName;
        public string SettingsPath => Path.Combine(_dir, "settings.json");
        public readonly StatusService Status = new();
        public readonly RecentActionsService Recent = new();
        public readonly AppSettings App = new();
        public readonly WindowSizerViewModel Vm;
        public Target Live = new();
        public int Scans;
        public Func<CancellationToken, List<WindowInfo>>? Scan;
        public Func<IntPtr, WindowInfo?>? ReadOverride;
        public Action? AfterShow;
        public Action? AfterPosition;
        public WindowSizerLogic.FrameInsets? DestinationInsets;
        public bool IgnoreChanges;
        public readonly List<(IntPtr Handle, string Operation)> Writes = [];
        public readonly List<RECT> Positions = [];

        public Fixture()
        {
            Vm = new(this, new JsonStorageService(this), Status, Recent, App, this, this, SettingsPath);
        }

        public async Task Start(bool visible = true, string json = """{"autoRefreshSeconds":0}""")
        {
            await File.WriteAllTextAsync(SettingsPath, json);
            Vm.OnShellVisibilityChanged(visible);
            Vm.OnPageVisibilityChanged(visible);
            await Vm.InitializeAsync();
        }

        public List<WindowInfo> EnumerateWindows(CancellationToken token)
        {
            Interlocked.Increment(ref Scans);
            return Scan?.Invoke(token) ?? [Live.Row()];
        }

        public WindowInfo? Read(IntPtr handle) =>
            ReadOverride is null ? Live.Row((int)handle) : ReadOverride(handle);

        public List<(IntPtr handle, RECT work)> EnumerateMonitorWorkAreas() =>
            [(1, new RECT(0, 0, 1920, 1040)), (2, new RECT(-2560, -200, 0, 1200))];

        public IntPtr Foreground { get; set; } = 77;

        public void Show(IntPtr handle, int command)
        {
            Writes.Add((handle, command == SW_RESTORE ? "restore" : "maximize"));
            if (!IgnoreChanges) Live = Live with { Minimized = false, Maximized = command == SW_MAXIMIZE };
            AfterShow?.Invoke();
        }

        public bool Activate(IntPtr handle)
        {
            Writes.Add((handle, "activate"));
            if (!IgnoreChanges) Foreground = handle;
            return true;
        }

        public bool Pin(IntPtr handle, bool topmost)
        {
            Writes.Add((handle, "pin"));
            if (!IgnoreChanges) Live = Live with { Topmost = topmost };
            return true;
        }

        public bool Position(IntPtr handle, RECT outer)
        {
            Writes.Add((handle, "position"));
            Positions.Add(outer);
            var frame = DestinationInsets ?? Live.Insets;
            if (!IgnoreChanges) Live = Live with
            {
                X = outer.Left + frame.Left, Y = outer.Top + frame.Top, Insets = frame,
                Width = outer.Width - frame.Left - frame.Right, Height = outer.Height - frame.Top - frame.Bottom,
            };
            AfterPosition?.Invoke();
            return true;
        }

        public bool Available = true;
        public bool FailUnregister;
        public int Closes;
        public int Opens;
        public readonly Dictionary<int, (uint Modifiers, uint Key)> Active = [];
        public readonly List<int> Unregistered = [];
        public Func<uint, int?> RegisterError = _ => null;
        private HwndSourceHook? _hook;
        public bool Open(HwndSourceHook hook)
        {
            Opens++;
            _hook = hook;
            return Available;
        }

        public int? Register(int id, uint modifiers, uint key)
        {
            if (RegisterError(key) is int error) return error;
            Active.Add(id, (modifiers, key));
            return null;
        }

        public bool Unregister(int id)
        {
            Unregistered.Add(id);
            return !FailUnregister && Active.Remove(id);
        }

        public void Close()
        {
            Closes++;
            Active.Clear();
        }

        public bool Press(int id, uint key, uint modifiers = MOD_ALT | MOD_CONTROL)
        {
            bool handled = false;
            _hook!(1, WM_HOTKEY, id, (IntPtr)((key << 16) | modifiers), ref handled);
            return handled;
        }

        public string LogFilePath => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }

        public void Dispose()
        {
            Vm.Stop();
            Directory.Delete(_dir, recursive: true);
        }
    }

    // Keep changes to the DispatcherTimer, bound rows and refresh continuations on one UI thread.
    private static Task RunAsync(Func<Fixture, Task> test)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(new Action(async () =>
            {
                try
                {
                    using (var f = new Fixture()) await test(f);
                    done.SetResult();
                }
                catch (Exception ex) { done.SetException(ex); }
                finally { dispatcher.InvokeShutdown(); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public Task Merge_UpdatesTitleAndGeometryInPlace_PreservesDraft_ThenDropsReusedHandle() => RunAsync(async f =>
    {
        await f.Start();
        var vm = f.Vm;
        var original = vm.SelectedWindow = Assert.Single(vm.Windows);
        f.Live = f.Live with { Title = "Edited", Width = 700 };
        await vm.RefreshAsync();
        Assert.Same(original, vm.SelectedWindow);
        Assert.Equal("Edited", vm.SelectionHint);
        Assert.Equal(700, vm.EditWidth);
        vm.EditWidth = 900;
        f.Live = f.Live with { Width = 710 };
        await vm.RefreshAsync();
        Assert.Equal(900, vm.EditWidth);
        Assert.Equal(710, original.Width);

        f.Live = f.Live with { Pid = 202, Title = "Different process" };
        await vm.RefreshAsync();
        Assert.Null(vm.SelectedWindow);
        Assert.Equal(202, Assert.Single(vm.Windows).ProcessId);
        Assert.Equal("Edited", original.Title);
        Assert.False(vm.PinTopCommand.CanExecute(null));
    });

    [Fact]
    public Task ReusedHandle_DoesNotRedirectALayoutWhenRefreshClearsSelection() => RunAsync(async f =>
    {
        await f.Start();
        var vm = f.Vm;
        vm.SelectedWindow = Assert.Single(vm.Windows);
        f.Live = f.Live with { Created = f.Live.Created + 1 };
        await vm.RefreshAsync();
        Assert.Null(vm.SelectedWindow);
        var preset = new LayoutPreset { TargetProcessName = "editor", Width = 800, Height = 600 };
        vm.ApplyLayoutCommand.Execute(preset);
        Assert.Empty(f.Writes);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        vm.SelectedWindow = Assert.Single(vm.Windows);
        vm.ApplyLayoutCommand.Execute(preset);
        Assert.Single(f.Positions);
        await vm.RefreshAsync();
    });

    [Fact]
    public Task FailedScanClearsStaleTargetsAndCanRetry() => RunAsync(async f =>
    {
        var counts = new List<int?>();
        f.Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(f.Vm.LastWindowCount)) counts.Add(f.Vm.LastWindowCount);
        };
        await f.Start();
        f.Vm.SelectedWindow = Assert.Single(f.Vm.Windows);
        f.Scan = _ => throw new InvalidOperationException();
        await f.Vm.RefreshAsync();
        Assert.Empty(f.Vm.Windows);
        Assert.Null(f.Vm.SelectedWindow);
        Assert.Null(f.Vm.LastWindowCount);
        Assert.NotNull(f.Vm.RefreshWarning);
        Assert.False(f.Vm.IsWindowListEmpty);
        f.Scan = _ => [];
        await f.Vm.RefreshAsync();
        Assert.Null(f.Vm.RefreshWarning);
        Assert.True(f.Vm.IsWindowListEmpty);
        Assert.Equal(0, f.Vm.LastWindowCount);
        Assert.Equal([1, null, 0], counts);
    });

    [Theory]
    [InlineData("hide")]
    [InlineData("shutdown")]
    [InlineData("reopen")]
    [InlineData("retry")]
    public Task Refresh_CoalescesAndDiscardsHiddenOrLateResults(string action) => RunAsync(async f =>
    {
        await f.Start();
        var vm = f.Vm;
        var original = vm.SelectedWindow = Assert.Single(vm.Windows);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var titles = new List<string>();
        original.PropertyChanged += (_, _) => titles.Add(original.Title);
        f.Scan = token =>
        {
            if (entered.TrySetResult(token))
            {
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                // A native call can finish after cancellation and still produce a result.
                if (action == "retry") throw new InvalidOperationException();
                return [(f.Live with { Title = "Stale" }).Row()];
            }
            return [(f.Live with { Title = "Fresh" }).Row()];
        };

        var pending = vm.RefreshAsync();
        var first = await entered.Task;
        for (int i = 0; i < 5; i++) Assert.Same(pending, vm.RefreshAsync());
        Assert.True(vm.IsBusy);
        if (action == "shutdown") await vm.ShutdownAsync();
        if (action is "hide" or "reopen") vm.OnPageVisibilityChanged(false);
        if (action == "reopen")
        {
            vm.OnShellVisibilityChanged(false);
            vm.OnPageVisibilityChanged(true);
            vm.OnShellVisibilityChanged(true);
            vm.OnShellVisibilityChanged(false);
            vm.OnShellVisibilityChanged(true);
        }
        release.Set();
        await pending;
        Assert.False(vm.IsBusy);
        Assert.Equal(action != "retry", first.IsCancellationRequested);
        Assert.DoesNotContain("Stale", titles);
        Assert.Null(vm.RefreshWarning);
        if (action is "reopen" or "retry")
        {
            Assert.Equal(3, f.Scans);
            Assert.Equal("Fresh", Assert.Single(vm.Windows).Title);
        }
        else
        {
            await vm.RefreshAsync();
            Assert.Equal(2, f.Scans);
            Assert.Same(original, vm.SelectedWindow);
        }
    });

    [Fact]
    public Task HiddenStartup_NoPollingUntilBothShellAndToolAreVisible() => RunAsync(async f =>
    {
        await f.Start(false, """{"autoRefreshSeconds":1}""");
        var vm = f.Vm;
        vm.OnPageVisibilityChanged(true);
        await vm.RefreshAsync();
        vm.OnPageVisibilityChanged(false);
        vm.OnShellVisibilityChanged(true);
        await vm.RefreshAsync();
        Assert.Equal(0, f.Scans);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Scan = _ =>
        {
            if (f.Scans == 2) second.TrySetResult();
            return [f.Live.Row()];
        };
        vm.OnPageVisibilityChanged(true);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.OnShellVisibilityChanged(false);
        await Task.Delay(1150);
        Assert.Equal(2, f.Scans);
    });

    [Theory]
    [InlineData("pid")]
    [InlineData("thread")]
    [InlineData("class")]
    [InlineData("creation")]
    [InlineData("denied")]
    [InlineData("closed")]
    public Task EverySelectedActionAndLayoutFallback_RejectChangedTarget(string change) => RunAsync(async f =>
    {
        await f.Start();
        var vm = f.Vm;
        var selected = Assert.Single(vm.Windows);
        var replacement = change switch
        {
            "pid" => f.Live with { Pid = 203 },
            "thread" => f.Live with { Thread = 17 },
            "class" => f.Live with { Class = "Different" },
            "creation" => f.Live with { Created = f.Live.Created + 1 },
            "denied" => f.Live with { Created = 0 },
            _ => null,
        };
        f.ReadOverride = _ => replacement?.Row();
        var preset = new LayoutPreset { TargetProcessName = "EDITOR", Width = 800, Height = 600 };
        vm.ApplyLayoutCommand.Execute(preset);
        Assert.Empty(f.Writes);

        foreach (var command in new[] { vm.SnapLeftCommand, vm.BringToFrontCommand, vm.PinTopCommand,
            vm.UnpinTopCommand, vm.CenterCommand, vm.ApplyGeometryCommand, vm.MaximizeCommand,
            vm.RestoreWindowCommand, vm.NextMonitorCommand })
        {
            vm.SelectedWindow = selected;
            command.Execute(null);
            Assert.Null(vm.SelectedWindow);
        }
        vm.SelectedWindow = selected;
        vm.ApplySizePresetCommand.Execute(vm.SizePresets[0]);
        vm.SelectedWindow = selected;
        vm.ApplyLayoutCommand.Execute(preset);
        vm.SelectedWindow = selected;
        await vm.CaptureLayoutCommand.ExecuteAsync(null);
        Assert.Empty(vm.LayoutPresets);
        Assert.Null(vm.SelectedWindow);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Empty(f.Writes);
        Assert.Empty(f.Recent.Items);
        await vm.RefreshAsync();
    });

    [Fact]
    public Task InaccessibleOwner_StaysVisibleWithoutActionableControls() => RunAsync(async f =>
    {
        f.Live = f.Live with { Created = 0, Maximized = true };
        await f.Start();
        var vm = f.Vm;
        vm.SelectedWindow = Assert.Single(vm.Windows);
        Assert.Equal("Unverified", vm.SelectedWindow.StateLabel);
        Assert.False(vm.RestoreWindowCommand.CanExecute(null));
        Assert.False(vm.ApplySizePresetCommand.CanExecute(vm.SizePresets[0]));
        Assert.False(vm.PinTopCommand.CanExecute(null));
        Assert.True(vm.ClearSelectionCommand.CanExecute(null));
        Assert.Empty(f.Writes);
    });

    [Fact]
    public Task Resize_MinimizedWindowRestoresToMaximizedBeforeNormal() => RunAsync(async f =>
    {
        f.Live = f.Live with { Minimized = true };
        f.AfterShow = () =>
        {
            f.Live = f.Live with { Maximized = true };
            f.AfterShow = null;
        };
        await f.Start();
        f.Vm.SelectedWindow = Assert.Single(f.Vm.Windows);
        f.Vm.ApplySizePresetCommand.Execute(new SizePreset { Width = 800, Height = 600 });
        Assert.Equal(["restore", "restore", "position"], f.Writes.Select(w => w.Operation));
        Assert.Equal(800, f.Live.Width);
        Assert.Single(f.Recent.Items);
        await f.Vm.RefreshAsync();
    });

    [Fact]
    public Task CaptureAndApply_DoNotReuseCachedGeometryOfMinimizedWindow() => RunAsync(async f =>
    {
        await f.Start();
        var vm = f.Vm;
        vm.SelectedWindow = Assert.Single(vm.Windows);
        f.Live = f.Live with { Minimized = true };
        await vm.CaptureLayoutCommand.ExecuteAsync(null);
        vm.ApplyGeometryCommand.Execute(null);
        Assert.Empty(vm.LayoutPresets);
        Assert.Empty(f.Writes);
        await vm.RefreshAsync();
        Assert.False(vm.ApplyGeometryCommand.CanExecute(null));
        Assert.False(vm.CaptureLayoutCommand.CanExecute(null));
        Assert.Contains("Restore", vm.SelectionHint);

        f.Live = f.Live with { X = -610, Y = 100 };
        vm.ApplySizePresetCommand.Execute(new SizePreset { Width = 800, Height = 600 });
        Assert.Equal(["restore", "position"], f.Writes.Select(w => w.Operation));
        Assert.Equal((-610, 100, 800, 600), (f.Live.X, f.Live.Y, f.Live.Width, f.Live.Height));
        await vm.RefreshAsync();
        Assert.True(vm.CanEditGeometry);
        Assert.Equal(-610, vm.EditX);
        f.Live = f.Live with { Title = "New title", X = -700 };
        await vm.CaptureLayoutCommand.ExecuteAsync(null);
        var layout = Assert.Single(vm.LayoutPresets);
        Assert.Equal(("New title", -700), (layout.Name, layout.X));
    });

    [Fact]
    public Task Capture_WhenLiveReadThrows_DoesNotSaveCachedPosition() => RunAsync(async f =>
    {
        await f.Start();
        f.Vm.SelectedWindow = Assert.Single(f.Vm.Windows);
        f.ReadOverride = _ => throw new UnauthorizedAccessException();
        await f.Vm.CaptureLayoutCommand.ExecuteAsync(null);
        Assert.Empty(f.Vm.LayoutPresets);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Null(f.Vm.SelectedWindow);
        f.Vm.InvokeForegroundSnap(false);
        Assert.Empty(f.Writes);
        await f.Vm.RefreshAsync();
    });

    [Fact]
    public Task RefusedStateChangesAndClampedMoves_DoNotRecordSuccess() => RunAsync(async f =>
    {
        await f.Start();
        var vm = f.Vm;
        vm.SelectedWindow = Assert.Single(vm.Windows);
        f.IgnoreChanges = true;
        vm.MaximizeCommand.Execute(null);
        vm.PinTopCommand.Execute(null);
        vm.BringToFrontCommand.Execute(null);
        vm.SnapLeftCommand.Execute(null);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Contains("requested size", f.Status.Message);
        f.Live = f.Live with { Minimized = true };
        vm.CenterCommand.Execute(null);
        Assert.Equal("restore", f.Writes.Last().Operation);
        Assert.Contains("elevated", f.Status.Message);
        Assert.Single(f.Positions);
        Assert.Empty(f.Recent.Items);
        await vm.RefreshAsync();
    });

    [Fact]
    public Task ReusedAfterRestore_StopsBeforeMovingOrActivating() => RunAsync(async f =>
    {
        f.Live = f.Live with { Minimized = true };
        var service = new WindowService(f);
        var target = f.Live.Row();
        f.AfterShow = () => f.Live = f.Live with { Pid = 212 };
        Assert.Equal(WindowOutcome.Unavailable, service.Center(target));
        f.Live = new Target { Minimized = true };
        Assert.Equal(WindowOutcome.Unavailable, service.BringToFront(target));
        Assert.Equal(["restore", "restore"], f.Writes.Select(w => w.Operation));
        await Task.CompletedTask;
    });

    [Fact]
    public Task NextMonitor_MixedDpi_RecomputesOuterRectThenRemaximizes() => RunAsync(async f =>
    {
        f.Live = f.Live with { Maximized = true };
        f.DestinationInsets = new(12, 0, 12, 12);
        await f.Start();
        f.Vm.SelectedWindow = Assert.Single(f.Vm.Windows);
        f.Vm.NextMonitorCommand.Execute(null);
        Assert.Equal(["restore", "position", "position", "maximize"], f.Writes.Select(w => w.Operation));
        Assert.Equal((-2470, -160, 640, 480), (f.Live.X, f.Live.Y, f.Live.Width, f.Live.Height));
        Assert.True(f.Live.Maximized);
        Assert.Single(f.Recent.Items);
        await f.Vm.RefreshAsync();
    });

    [Fact]
    public Task NextMonitor_OwnerChangedAfterMove_NoCorrectionOrRemaximize() => RunAsync(async f =>
    {
        f.Live = f.Live with { Maximized = true };
        f.DestinationInsets = new(11, 0, 11, 11);
        f.AfterPosition = () => f.Live = f.Live with { Thread = 18 };
        await f.Start();
        f.Vm.SelectedWindow = Assert.Single(f.Vm.Windows);
        f.Vm.NextMonitorCommand.Execute(null);
        Assert.Equal(["restore", "position"], f.Writes.Select(w => w.Operation));
        Assert.Null(f.Vm.SelectedWindow);
        Assert.Empty(f.Recent.Items);
        await f.Vm.RefreshAsync();
    });

    [Fact]
    public Task LegacySettings_RoundTripAndForegroundLayout_RetainsBindingsWhenLayoutRemoved() => RunAsync(async f =>
    {
        const string legacy = """
            {"sizePresets":[{"name":"Wide","width":1200,"height":640}],
             "layoutPresets":[{"name":"Left","x":-940,"y":-80,"width":820,"height":700,"targetProcessName":"EDITOR"}],
             "hotkeys":[{"id":"old","action":6,"layoutPresetName":"LEFT","modifiers":16387,"virtualKey":75}],
             "autoRefreshSeconds":0}
            """;
        await f.Start(true, legacy);
        var vm = f.Vm;
        var preset = Assert.Single(vm.LayoutPresets);
        var key = Assert.Single(vm.Hotkeys);
        Assert.Equal("Wide", Assert.Single(vm.SizePresets).Name);
        vm.ApplyLayoutCommand.Execute(preset);
        Assert.Equal((IntPtr)55, f.Writes.Last().Handle);
        Assert.Equal((-940, -80, 820, 700), (f.Live.X, f.Live.Y, f.Live.Width, f.Live.Height));
        await vm.RefreshAsync();
        vm.SelectedWindow = Assert.Single(vm.Windows);
        var id = Assert.Single(f.Active).Key;
        Assert.True(f.Press(id, 75));
        Assert.Equal(f.Foreground, f.Writes.Last().Handle);
        await vm.RemoveLayoutCommand.ExecuteAsync(preset);
        Assert.Empty(f.Active);
        Assert.Contains("missing", key.RegistrationStatus);
        Assert.False(f.Press(id, 75));
        vm.NewLayoutName = "Left";
        await vm.CaptureLayoutCommand.ExecuteAsync(null);
        Assert.Single(f.Active);
        Assert.False(vm.HasHotkeyWarning);
        await vm.ShutdownAsync();
        var saved = await new JsonStorageService(f).LoadAsync<WindowSizerSettings>(f.SettingsPath, () => throw new InvalidOperationException());
        Assert.Equal("old", Assert.Single(saved.Hotkeys).Id);
        Assert.Equal(-940, Assert.Single(saved.LayoutPresets).X);
        Assert.Equal(0, saved.AutoRefreshSeconds);
        Assert.DoesNotContain("registrationStatus", await File.ReadAllTextAsync(f.SettingsPath));
    });

    [Fact]
    public Task ForegroundCommands_RunWhileHidden_RejectReplacementAndSkipAllRefreshes() => RunAsync(async f =>
    {
        await f.Start(false);
        var vm = f.Vm;
        var left = f.Active.Single(pair => pair.Value.Key == 0x25);
        Assert.True(f.Press(left.Key, 0x25));
        vm.InvokeForegroundSnap(false);
        Assert.Equal(2, f.Writes.Count);
        Assert.All(f.Writes, w => Assert.Equal(f.Foreground, w.Handle));
        int reads = 0;
        f.ReadOverride = handle => (++reads % 2 == 0 ? f.Live with { Created = 9999 } : f.Live).Row((int)handle);
        vm.InvokeForegroundSnap(true);
        Assert.True(f.Press(left.Key, 0x25));
        Assert.Equal(2, f.Writes.Count);
        Assert.Equal(2, f.Recent.Items.Count);
        Assert.Equal(0, f.Scans);
    });

    [Fact]
    public Task HotkeyErrors_ArePerBindingAndRetryable_WithNoPhantomActiveBindings() => RunAsync(async f =>
    {
        f.RegisterError = key => key switch
        {
            0x25 => ERROR_HOTKEY_ALREADY_REGISTERED,
            0x27 => ERROR_INVALID_PARAMETER,
            0x26 => throw new InvalidOperationException(),
            _ => null,
        };
        await f.Start(false);
        var vm = f.Vm;
        Assert.Equal("3 of 6 active", vm.HotkeyStatusText);
        Assert.Contains("already registered", vm.Hotkeys[0].RegistrationStatus);
        Assert.Contains("invalid", vm.Hotkeys[1].RegistrationStatus);
        Assert.Contains("failed", vm.Hotkeys[2].RegistrationStatus);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.All(f.Active.Values, key => Assert.Equal(MOD_NOREPEAT | MOD_ALT | MOD_CONTROL, key.Modifiers));
        f.RegisterError = _ => null;
        vm.RefreshHotkeyRegistrations();
        Assert.Equal(3, f.Unregistered.Count);
        Assert.Equal("6 of 6 active", vm.HotkeyStatusText);
        Assert.False(vm.HasHotkeyWarning);
        Assert.All(vm.Hotkeys, b => Assert.Equal("Active", b.RegistrationStatus));
    });

    [Fact]
    public Task InvalidAndDuplicateBindings_GetReasonsEvenWithoutHost() => RunAsync(async f =>
    {
        f.Available = false;
        await f.Start(false, """
            {"hotkeys":[{"modifiers":3,"virtualKey":37,"action":0},
                        {"modifiers":16387,"virtualKey":37,"action":1},
                        {"modifiers":16384,"virtualKey":75},
                        {"modifiers":3,"virtualKey":73,"action":42},
                        {"modifiers":3,"virtualKey":71,"enabled":false}]}
            """);
        var vm = f.Vm;
        Assert.Equal("0 of 4 active", vm.HotkeyStatusText);
        Assert.Contains("unavailable", vm.Hotkeys[0].RegistrationStatus);
        Assert.Contains("Snap left", vm.Hotkeys[1].RegistrationStatus);
        Assert.Contains("modifier", vm.Hotkeys[2].RegistrationStatus);
        Assert.Contains("Unknown action", vm.Hotkeys[3].RegistrationStatus);
        Assert.Equal("Disabled", vm.Hotkeys[4].RegistrationStatus);
        f.Available = true;
        await vm.SetHotkeyEnabledAsync(vm.Hotkeys[0], false);
        Assert.Single(f.Active);
        Assert.Equal("Active", vm.Hotkeys[1].RegistrationStatus);
        Assert.Equal("1 of 3 active", vm.HotkeyStatusText);
    });

    [Fact]
    public Task ReapplyGlobalSwitchAndShutdown_ReleaseEveryIdAndIgnoreQueuedMessages() => RunAsync(async f =>
    {
        f.App.GlobalHotkeysEnabled = false;
        await f.Start(false);
        var vm = f.Vm;
        Assert.Equal(0, f.Opens);
        Assert.Equal("Off", vm.HotkeyStatusText);
        f.App.GlobalHotkeysEnabled = true;
        vm.RefreshHotkeyRegistrations();
        var original = f.Active.Keys.ToArray();
        Assert.Equal(6, original.Length);
        Assert.False(f.Press(original[0], 0x27));
        Assert.False(f.Press(original[0], 0x25, MOD_ALT));
        await vm.SetHotkeyEnabledAsync(vm.Hotkeys[0], false);
        Assert.Equal(original, f.Unregistered);
        Assert.False(f.Press(original[0], 0x25));
        Assert.Equal(5, vm.ActiveHotkeyCount);

        f.App.GlobalHotkeysEnabled = false;
        vm.RefreshHotkeyRegistrations();
        Assert.Empty(f.Active);
        Assert.Equal(11, f.Unregistered.Count);
        f.App.GlobalHotkeysEnabled = true;
        vm.RefreshHotkeyRegistrations();
        var last = f.Active.First();
        await vm.ShutdownAsync();
        await vm.ShutdownAsync();
        vm.RefreshHotkeyRegistrations();
        vm.InvokeForegroundSnap(true);
        Assert.Equal(16, f.Unregistered.Count);
        Assert.Equal(1, f.Closes);
        Assert.Empty(f.Active);
        Assert.False(f.Press(last.Key, last.Value.Key));
        Assert.Empty(f.Writes);
    });

    [Fact]
    public Task FailedUnregister_ClosesOwnerBeforeRetry() => RunAsync(async f =>
    {
        await f.Start(false);
        f.FailUnregister = true;
        f.Vm.RefreshHotkeyRegistrations();
        Assert.Equal(6, f.Unregistered.Count);
        Assert.Equal(1, f.Closes);
        Assert.Equal(6, f.Active.Count);
        f.Vm.Stop();
        Assert.Empty(f.Active);
        Assert.Equal(12, f.Unregistered.Count);
    });
}
