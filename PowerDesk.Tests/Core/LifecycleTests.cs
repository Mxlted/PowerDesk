using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Navigation;
using PowerDesk.Core.Services;

namespace PowerDesk.Tests.Core;

public sealed class LifecycleTests
{
    private readonly Log _log = new();
    private readonly string _name = @"Local\PowerDesk.Tests." + Guid.NewGuid().ToString("N");

    private sealed class Log : ILogger
    {
        public string LogFilePath => "";
        public List<string> Problems { get; } = [];
        public void Info(string message) { }
        public void Warn(string message) => Problems.Add(message);
        public void Error(string message, Exception? ex = null) => Problems.Add(message);
    }

    private sealed class Tool(string id) : IPowerDeskModule, INotifyPropertyChanged
    {
        public string Id => id;
        public string DisplayName => id;
        public string IconGeometry => "";
        public string Description => "Description";
        public bool RequiresAdminForFullControl => false;
        public INotifyPropertyChanged StartupWarningSource => this;
        public event PropertyChangedEventHandler? PropertyChanged;
        public string? StartupWarning
        {
            get;
            set { field = value; PropertyChanged?.Invoke(this, new(nameof(StartupWarning))); }
        }
        public Func<Task> Start { get; init; } = () => Task.CompletedTask;
        public Func<Task> Stop { get; init; } = () => Task.CompletedTask;
        public List<bool> Stops { get; } = [];
        public System.Windows.Controls.UserControl CreateView() => throw new NotSupportedException();
        public Task InitializeAsync() => Start();
        public Task ShutdownAsync(bool persist)
        {
            Stops.Add(persist);
            return Stop();
        }
    }

    [Fact]
    public async Task Retry_ClearsRecoverableWarningButKeepsSettingsProtection()
    {
        var first = new Tool("First") { StartupWarning = "Retry" };
        var second = new Tool("Second") { StartupWarning = "Retry" };
        var nav = new ToolNavigation([first, second]);
        await new AppLifetime(_log).StartAsync(nav, _ => { });
        nav.Tools[1].MarkSettingsProtected();
        first.StartupWarning = second.StartupWarning = null;
        Assert.Equal(ToolState.Ready, nav.Tools[0].State);
        Assert.Null(nav.Tools[0].StartupNote);
        Assert.Equal(ToolState.Limited, nav.Tools[1].State);
        Assert.Contains("Saving is paused", nav.Tools[1].StartupNote);
        Assert.True(nav.Tools[1].CanOpen);
        first.StartupWarning = "Error after startup";
        Assert.Null(nav.Tools[0].StartupNote);
    }

    [Fact]
    public async Task PartialStartup_AllowsRetryWhileFailedToolStaysUnavailable()
    {
        var lifetime = new AppLifetime(_log);
        var ready = new Tool("Ready");
        var limited = new Tool("Limited") { StartupWarning = "Could not read all sources." };
        var unavailable = new Tool("Unavailable") { Start = () => throw new IOException() };
        var nav = new ToolNavigation([ready, limited, unavailable]);
        var notified = new List<string>();
        nav.Search("ready");
        await lifetime.StartAsync(nav, notified.Add);

        Assert.True(lifetime.StartupComplete);
        Assert.Equal(3, notified.Count);
        Assert.Equal(ToolState.Ready, Assert.Single(nav.Results).State);
        Assert.Equal("Description", nav.Find("Ready")!.ToolTip);
        Assert.True(nav.Find("Limited")!.CanOpen);
        Assert.Equal(ToolState.Limited, nav.Find("Limited")!.State);
        Assert.Contains(limited.StartupWarning, nav.Find("Limited")!.ToolTip);
        Assert.False(nav.Find("Unavailable")!.CanOpen);
        Assert.Equal(ToolState.Failed, nav.Find("Unavailable")!.State);
        Assert.Equal(2, _log.Problems.Count);

        await lifetime.StopAsync(() => Task.FromResult(true));
        Assert.True(Assert.Single(ready.Stops));
        Assert.True(Assert.Single(limited.Stops));
        Assert.False(Assert.Single(unavailable.Stops));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseDuringStartup_DoesNotWaitForLateScanSaveDefaultsOrReopenPage(bool fails)
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new Tool("Scanning") { Start = () => pending.Task };
        var fast = new Tool("Loaded");
        var nav = new ToolNavigation([slow, fast]);
        var lifetime = new AppLifetime(_log);
        var notifications = new List<string>();
        var startup = lifetime.StartAsync(nav, notifications.Add);
        Assert.False(lifetime.StartupComplete);
        Assert.Equal(["Loaded"], notifications);
        await lifetime.StopAsync(() => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(lifetime.IsStopping);
        Assert.False(Assert.Single(slow.Stops));
        Assert.True(Assert.Single(fast.Stops));
        if (fails) pending.SetException(new IOException());
        else pending.SetResult();
        await startup;
        Assert.Equal(["Loaded"], notifications);
        Assert.False(lifetime.StartupComplete);
        Assert.False(nav.Find("Scanning")!.CanOpen);
    }

    [Fact]
    public async Task SessionEndDuringClose_SharesOneShutdownAndQueuesShellBeforeTools()
    {
        var saves = 0;
        var sequence = new List<string>();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new Tool("Slow") { Stop = () => { sequence.Add("Slow"); return pending.Task; } };
        var broken = new Tool("Broken") { Stop = () => throw new IOException() };
        var last = new Tool("Last");
        var lifetime = new AppLifetime(_log);
        await lifetime.StartAsync(new ToolNavigation([slow, broken, last]), _ => { });

        Task<bool> Save() { sequence.Add("Shell"); saves++; return Task.FromResult(false); }
        var close = lifetime.StopAsync(Save);
        var session = lifetime.StopAsync(Save);
        Assert.Same(close, session);
        Assert.False(session.IsCompleted);
        Assert.Equal(["Shell", "Slow"], sequence);
        Assert.True(Assert.Single(last.Stops));
        pending.SetResult();
        await session;
        Assert.Equal(1, saves);
        Assert.Equal(2, _log.Problems.Count);
        Assert.Same(close, lifetime.StopAsync(null));
    }

    [Fact]
    public async Task ReentrantSessionEnd_SeesTheShutdownAlreadyInProgress()
    {
        var lifetime = new AppLifetime(_log);
        var tool = new Tool("Test");
        await lifetime.StartAsync(new ToolNavigation([tool]), _ => { });
        Task? nested = null;
        var close = lifetime.StopAsync(() =>
        {
            nested = lifetime.StopAsync(null);
            return Task.FromResult(true);
        });
        await close;
        Assert.Same(close, nested);
        Assert.True(Assert.Single(tool.Stops));
    }

    [Fact]
    public async Task SessionEndBeforeSettingsLoad_SuppressesLaterStartup()
    {
        var lifetime = new AppLifetime(_log);
        await lifetime.StopAsync(null);
        var starts = 0;
        var tool = new Tool("Late") { Start = () => { starts++; return Task.CompletedTask; } };
        await lifetime.StartAsync(new ToolNavigation([tool]), _ => starts++);
        Assert.Equal(0, starts);
        Assert.Empty(tool.Stops);
    }

    [Fact]
    public async Task Reset_StillStopsToolsButSkipsPersistenceEvenIfSessionEnds()
    {
        var lifetime = new AppLifetime(_log);
        var active = new Tool("Active");
        await lifetime.StartAsync(new ToolNavigation([active]), _ => { });
        await lifetime.StopAsync(null);
        var saves = 0;
        await lifetime.StopAsync(() => { saves++; return Task.FromResult(true); });
        Assert.Equal(0, saves);
        Assert.False(Assert.Single(active.Stops));
    }

    [Fact]
    public Task SessionEnd_PumpsDispatcherForWritesAndReturnsOnTimeout()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                var write = dispatcher.InvokeAsync(() => 42).Task;
                App.WaitWithPump(write, TimeSpan.FromSeconds(2));
                Assert.True(write.IsCompletedSuccessfully);
                var stalled = new TaskCompletionSource();
                App.WaitWithPump(stalled.Task, TimeSpan.FromMilliseconds(50));
                Assert.False(stalled.Task.IsCompleted);
                stalled.SetResult();
                completed.SetResult();
            }
            catch (Exception ex) { completed.SetException(ex); }
            finally { dispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void FailureToCreateTrayIcon_DoesNotProvideAHideTarget()
    {
        using var tray = new TrayIconService(_log);
        tray.Initialize([], () => throw new InvalidOperationException());
        Assert.False(tray.IsAvailable);
        Assert.Contains("Tray icon init", _log.Problems);
        tray.ShowBalloon("Hidden", "No icon");
        tray.Dispose();
        Assert.False(tray.IsAvailable);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("failed")]
    [InlineData("null process")]
    [InlineData("started")]
    public void Relaunch_KeepsOwnershipAndActivationThroughoutThePrompt(string scenario)
    {
        using var activation = new AutoResetEvent(false);
        using var owner = new SingleInstance(_name, _log);
        Assert.Equal(InstanceResult.Acquired, owner.Acquire(TimeSpan.Zero, () => activation.Set()));
        ProcessStartInfo? request = null;
        InstanceResult? during = null;
        var outcome = owner.Relaunch(true, info =>
        {
            request = info;
            using var other = new SingleInstance(_name, _log);
            during = other.Acquire(TimeSpan.Zero, () => { });
            return scenario switch
            {
                "cancel" => throw new Win32Exception(1223),
                "failed" => throw new IOException(),
                "started" => new Process(),
                _ => null,
            };
        });
        Assert.Equal(App.RelaunchArg, request?.Arguments);
        Assert.Equal("runas", request?.Verb);
        Assert.True(request?.UseShellExecute);
        Assert.Equal(scenario switch
        {
            "started" => RelaunchResult.Started,
            "cancel" => RelaunchResult.Cancelled,
            _ => RelaunchResult.Failed,
        }, outcome);
        Assert.Equal(InstanceResult.Activated, during);
        Assert.True(activation.WaitOne(TimeSpan.FromSeconds(3)));
        using var second = new SingleInstance(_name, _log);
        Assert.Equal(InstanceResult.Activated, second.Acquire(TimeSpan.Zero, () => { }));
        Assert.True(activation.WaitOne(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task RelaunchedCopy_WaitsUntilOwnerExitsAndThenAcceptsActivation()
    {
        var attempting = new ManualResetEventSlim();
        var acquired = new TaskCompletionSource<InstanceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new SingleInstance(_name, _log);
        try
        {
            Assert.Equal(InstanceResult.Acquired, owner.Acquire(TimeSpan.Zero, () => { }));
            var thread = new Thread(() =>
            {
                try
                {
                    using var signal = new AutoResetEvent(false);
                    using var child = new SingleInstance(_name, _log);
                    attempting.Set();
                    acquired.SetResult(child.Acquire(TimeSpan.FromSeconds(5), () => signal.Set()));
                    finished.SetResult(signal.WaitOne(TimeSpan.FromSeconds(5)));
                }
                catch (Exception ex) { finished.TrySetException(ex); }
            }) { IsBackground = true };
            thread.Start();
            Assert.True(attempting.Wait(TimeSpan.FromSeconds(3)));
            Thread.Sleep(75);
            Assert.False(acquired.Task.IsCompleted);
        }
        finally { owner.Dispose(); }
        Assert.Equal(InstanceResult.Acquired, await acquired.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        using var second = new SingleInstance(_name, _log);
        Assert.Equal(InstanceResult.Activated, second.Acquire(TimeSpan.Zero, () => { }));
        Assert.True(await finished.Task);
        attempting.Dispose();
    }

    [Fact]
    public async Task RelaunchTimeout_DoesNotPretendAClosingWindowCanReceiveActivation()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var activations = 0;
        var owner = Task.Run(() =>
        {
            using var original = new SingleInstance(_name, _log);
            Assert.Equal(InstanceResult.Acquired, original.Acquire(TimeSpan.Zero, () => Interlocked.Increment(ref activations)));
            started.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        });
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(3)));
            using var child = new SingleInstance(_name, _log);
            var result = child.Acquire(TimeSpan.FromMilliseconds(50), () => { });
            Assert.Equal(InstanceResult.TimedOut, result);
            Assert.Equal(0, activations);
        }
        finally
        {
            release.Set();
            await owner;
        }
    }

    [Fact]
    public void KernelNameCollision_DoesNotAllowAnUnlockedCopy()
    {
        using var conflict = new EventWaitHandle(false, EventResetMode.ManualReset, _name + ".SingleInstance");
        using var app = new SingleInstance(_name, _log);
        Assert.Equal(InstanceResult.Unavailable, app.Acquire(TimeSpan.Zero, () => { }));
        Assert.Equal(RelaunchResult.Failed, app.Relaunch(false, _ => new Process()));
    }
}
