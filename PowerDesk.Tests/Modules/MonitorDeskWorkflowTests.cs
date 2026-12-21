using System.IO;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.MonitorDesk.Models;
using PowerDesk.Modules.MonitorDesk.Services;
using PowerDesk.Modules.MonitorDesk.ViewModels;

namespace PowerDesk.Tests.Modules;

public sealed class MonitorDeskWorkflowTests
{
    private static MonitorInfo Screen(string name, int x, bool primary = false, int y = 0, int width = 1920) => new()
    {
        DeviceName = name, DisplayNumber = MonitorLayoutLogic.ParseDisplayNumber(name), IsPrimary = primary,
        X = x, Y = y, Width = width, Height = 1080,
    };

    private static MonitorInfo[] Original => [Screen("A1", 0, true), Screen("B2", 1920)];
    private static MonitorLayoutPreset Swap => new()
    {
        Name = "Dock",
        Displays =
        [
            new() { DeviceName = "A1", DisplayNumber = 1, X = -1920, Y = -120, Width = 1920, Height = 1080 },
            new() { DeviceName = "B2", DisplayNumber = 2, IsPrimary = true, Width = 1920, Height = 1080 },
        ],
    };

    // Pending registry positions and the visible desktop are separate until Commit.
    private sealed class Fixture : IDisplayApi, ILogger, IConfirmationService
    {
        public MonitorInfo[] Connected = Original;
        public readonly List<MonitorLayoutDisplay> Stages = [];
        public readonly Dictionary<string, MonitorLayoutDisplay> Pending = new(StringComparer.OrdinalIgnoreCase);
        public int Commits;
        public int Reads;
        public Action<int>? OnRead;
        public Func<int, int> OnStage = _ => 0;
        public Func<int, int> OnCommit = _ => 0;
        public bool IgnoreCommit;
        public readonly StatusService Status = new();
        public readonly RecentActionsService Recent = new();
        public readonly List<string> Prompts = [];
        public bool Confirmed = true;
        public Action? DuringPrompt;

        public IReadOnlyList<MonitorInfo> Read()
        {
            Reads++;
            OnRead?.Invoke(Reads);
            return Connected;
        }

        public int Stage(MonitorLayoutDisplay display)
        {
            Stages.Add(display);
            var code = OnStage(Stages.Count);
            if (code is 0 or 1) Pending[display.DeviceName] = display;
            return code;
        }

        public int Commit()
        {
            var code = OnCommit(++Commits);
            if (code != 0 || IgnoreCommit) return code;
            Connected = Connected.Select(m => Pending.TryGetValue(m.DeviceName, out var d)
                ? Screen(m.DeviceName, d.X, d.IsPrimary, d.Y, m.Width) : m).ToArray();
            Pending.Clear();
            return code;
        }

        public LayoutResult Apply(IReadOnlyList<MonitorLayoutDisplay>? target = null)
            => new DisplayLayoutService(this).ApplyPositions(MonitorLayoutLogic.BuildTargetLayout(Original, []), target ?? Swap.Displays);

        public MonitorDeskViewModel Open()
        {
            var vm = new MonitorDeskViewModel(this, new JsonStorageService(this), Status, Recent, this, string.Empty)
            {
                Confirmation = this, SelectedLayout = Swap,
            };
            vm.Refresh();
            return vm;
        }

        public bool Confirm(string message, string title, bool destructive = false)
        {
            Prompts.Add(message);
            DuringPrompt?.Invoke();
            return Confirmed;
        }

        public string LogFilePath => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }

    [Fact]
    public void Preflight_RejectsDuplicateAndIncompleteRequestsAtServiceBoundary()
    {
        var f = new Fixture();
        var targets = Swap.Displays;
        var duplicate = f.Apply([.. targets, new MonitorLayoutDisplay { DeviceName = "a1" }]);
        Assert.Equal(LayoutOutcome.Failed, duplicate.Outcome);
        Assert.Contains("Ambiguous", duplicate.Message);
        Assert.Equal(LayoutOutcome.Failed, f.Apply([targets[0]]).Outcome);
        Assert.Equal(LayoutOutcome.Failed, f.Apply([]).Outcome);
        targets[1].DeviceName = "";
        Assert.Contains("no device name", f.Apply(targets).Message);
        Assert.Empty(f.Stages);
        Assert.Equal(0, f.Commits);
    }

    [Fact]
    public void Preflight_UnavailableOrChangedSnapshotsNeverStage()
    {
        var f = new Fixture();
        foreach (var current in new MonitorInfo[][]
        {
            [], [Original[0]], [.. Original, Screen("C3", 3840)],
            [Original[0], Screen("REPLACED2", 1920)], [Original[0], Screen("a1", 1920)],
            [Original[0], Screen("B2", 1920, width: 1280)], [Original[0], Screen("B2", 1920, y: 100)],
            [Screen("A1", 0), Screen("B2", 1920, primary: true)],
        })
        {
            f.Connected = current;
            Assert.Equal(LayoutOutcome.Failed, f.Apply().Outcome);
        }
        f.OnRead = _ => throw new IOException("read failed");
        Assert.Contains("read failed", f.Apply().Message);
        Assert.Empty(f.Stages);
    }

    [Fact]
    public void Stage_FirstFailureDoesNotCommitOrClaimRollback()
    {
        var f = new Fixture { OnStage = _ => -2 };
        var result = f.Apply();
        Assert.Equal(LayoutOutcome.Failed, result.Outcome);
        Assert.Contains("stage B2", result.Message);
        Assert.Contains("not supported", result.Message);
        Assert.DoesNotContain("Rolled back", result.Message);
        Assert.Single(f.Stages);
        Assert.Equal(0, f.Commits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stage_LaterFailureReinstatesOldPrimaryFirstAndChecksTheWholeLayout(bool throws)
    {
        var f = new Fixture { OnStage = i => i != 2 ? 0 : throws ? throw new IOException("staging error") : -3 };
        var result = f.Apply();
        Assert.Equal(LayoutOutcome.Failed, result.Outcome);
        Assert.Contains("stage A1", result.Message);
        Assert.Contains(throws ? "staging error" : "registry", result.Message);
        Assert.Contains("Rolled back", result.Message);
        Assert.Equal(["B2", "A1", "A1", "B2"], f.Stages.Select(d => d.DeviceName));
        Assert.True(f.Stages[2].IsPrimary);
        Assert.False(f.Stages[3].IsPrimary);
        Assert.Equal(1920, f.Stages[3].X);
        Assert.Equal(1, f.Commits);
        Assert.Empty(f.Pending);
    }

    [Fact]
    public void Rollback_ReportsEachFailureAndNeverCommitsAPartialRecovery()
    {
        var f = new Fixture
        {
            OnCommit = _ => -1,
            OnStage = n => n switch { 3 => throw new IOException("restore error"), 4 => -3, _ => 0 },
        };
        var result = f.Apply();
        Assert.Equal(LayoutOutcome.RecoveryRequired, result.Outcome);
        Assert.Contains("commit", result.Message);
        Assert.Contains("driver failed", result.Message);
        Assert.Contains("Rollback failed", result.Message);
        Assert.Contains("restore A1", result.Message);
        Assert.Contains("restore error", result.Message);
        Assert.Contains("restore B2", result.Message);
        Assert.Contains("registry", result.Message);
        Assert.Equal(4, f.Stages.Count);
        Assert.Equal(1, f.Commits);
    }

    [Theory]
    [InlineData(-2, "not supported")]
    [InlineData(1, "restarted")]
    [InlineData(42, "commit exception")]
    public void Rollback_CommitFailuresRetainOriginalError(int code, string detail)
    {
        var f = new Fixture
        {
            OnCommit = i => i == 1 ? -1 : code == 42 ? throw new IOException("commit exception") : code,
        };
        var result = f.Apply();
        Assert.Equal(LayoutOutcome.RecoveryRequired, result.Outcome);
        Assert.Contains("driver failed", result.Message);
        Assert.Contains("Rollback failed", result.Message);
        Assert.Contains(detail, result.Message);
        Assert.Equal(2, f.Commits);
    }

    [Fact]
    public void Rollback_ExternalMoveBeforeCommitIsNotOverwritten()
    {
        var f = new Fixture();
        f.OnStage = i =>
        {
            if (i == 2) f.Connected = [Original[0], Screen("B2", 1920, y: 200)];
            return 0;
        };
        var result = f.Apply();
        Assert.Equal(LayoutOutcome.RecoveryRequired, result.Outcome);
        Assert.Equal(0, f.Commits);
        Assert.Equal(200, f.Connected[1].Y);
    }

    [Fact]
    public void Rollback_UnplugWhileRestagingDoesNotCommit()
    {
        var f = new Fixture { OnCommit = _ => -1 };
        f.OnStage = i =>
        {
            if (i == 4) f.Connected = [Original[0]];
            return 0;
        };
        var result = f.Apply();
        Assert.Equal(LayoutOutcome.RecoveryRequired, result.Outcome);
        Assert.Contains("B2 is not connected", result.Message);
        Assert.Equal(1, f.Commits);
    }

    [Fact]
    public void Rollback_RequiresVerifiedPositionsEvenAfterSuccessfulReturnCode()
    {
        var f = new Fixture { IgnoreCommit = true };
        f.OnCommit = i =>
        {
            f.Connected = [Original[0], Screen("B2", -1920)];
            return i == 1 ? -1 : 0;
        };
        var result = f.Apply();
        Assert.Equal(LayoutOutcome.RecoveryRequired, result.Outcome);
        Assert.Contains("Rollback failed", result.Message);
        Assert.Contains("-1920,0", result.Message);
        Assert.Equal(2, f.Commits);
    }

    [Fact]
    public async Task Preview_CancelAndBusyCommandsLeaveTheLayoutAlone()
    {
        var f = new Fixture { Confirmed = false };
        var vm = f.Open();
        vm.SelectedMonitor = vm.Monitors[1];
        vm.EditX = "-1920";
        var preview = vm.LayoutPreview;
        Assert.NotNull(preview);
        Assert.Contains("0,0 Primary → -1920,-120 Secondary", preview);
        Assert.Contains("1920,0 Secondary → 0,0 Primary", preview);
        var blocked = false;
        f.DuringPrompt = () =>
        {
            blocked = vm.IsBusy && !vm.RefreshCommand.CanExecute(null) && !vm.ApplySelectedMonitorPositionCommand.CanExecute(null);
            vm.Refresh();
            vm.ApplySelectedMonitorPositionCommand.Execute(null);
        };
        await vm.ApplyLayoutCommand.ExecuteAsync(null);
        Assert.True(blocked);
        Assert.Contains(preview, Assert.Single(f.Prompts));
        Assert.False(vm.IsBusy);
        Assert.Equal(1, f.Reads);
        Assert.Empty(f.Stages);
        Assert.Null(vm.RestorePreview);
        Assert.Empty(f.Recent.Items);
        Assert.Contains("cancelled", f.Status.Message);
    }

    [Fact]
    public async Task Preview_UnplugDuringConfirmationBlocksApplyAndReconnectRebuildsPreview()
    {
        var f = new Fixture();
        var vm = f.Open();
        var selected = vm.SelectedLayout;
        f.DuringPrompt = () => f.Connected = [Original[0]];
        await vm.ApplyLayoutCommand.ExecuteAsync(null);
        Assert.Empty(f.Stages);
        Assert.Empty(f.Recent.Items);
        Assert.Contains("B2 is not connected", vm.LayoutWarning);
        Assert.Contains("B2 is not connected", vm.LayoutPreview);
        Assert.False(vm.ApplyLayoutCommand.CanExecute(null));
        await vm.ApplyLayoutCommand.ExecuteAsync(null);
        Assert.Single(f.Prompts);
        f.Connected = Original;
        vm.Refresh();
        Assert.Same(selected, vm.SelectedLayout);
        Assert.True(vm.ApplyLayoutCommand.CanExecute(null));
        Assert.Empty(vm.LayoutWarning);
    }

    [Fact]
    public async Task Apply_GridUsesTheVerifiedSnapshot()
    {
        var f = new Fixture();
        var vm = f.Open();
        var afterCommit = 0;
        f.OnRead = _ =>
        {
            if (f.Commits > 0 && ++afterCommit > 1) throw new IOException("unexpected second read");
        };
        await vm.ApplyLayoutCommand.ExecuteAsync(null);
        Assert.Equal(StatusKind.Success, f.Status.Kind);
        Assert.True(vm.IsSelectedLayoutActive);
        Assert.Equal(1, afterCommit);
        Assert.Empty(vm.ReadWarning);
    }

    [Fact]
    public async Task Apply_UsesPrimaryFirstAndCanRestoreAfterReconnectWithExactNamesAndSizesOnly()
    {
        var f = new Fixture();
        var vm = f.Open();
        await vm.ApplyLayoutCommand.ExecuteAsync(null);
        Assert.Equal(StatusKind.Success, f.Status.Kind);
        Assert.Single(f.Recent.Items);
        Assert.True(vm.IsSelectedLayoutActive);
        Assert.False(vm.ApplyLayoutCommand.CanExecute(null));
        Assert.Equal(["B2", "A1"], f.Stages.Select(d => d.DeviceName));
        Assert.Equal((-1920, -120, false), (vm.Monitors[0].X, vm.Monitors[0].Y, vm.Monitors[0].IsPrimary));
        Assert.True(vm.Monitors[1].IsPrimary);
        Assert.Contains("-1920,-120 Secondary → 0,0 Primary", vm.RestorePreview);
        var after = f.Connected;
        foreach (var other in new MonitorInfo[][]
        {
            [after[1]], [Screen("REPLACED1", -1920), after[1]], [.. after, Screen("C3", 1920)],
            [Screen("A1", -1280, width: 1280), after[1]],
        })
        {
            f.Connected = other;
            vm.Refresh();
            Assert.False(vm.RestorePreviousCommand.CanExecute(null));
            await vm.RestorePreviousCommand.ExecuteAsync(null);
            Assert.Single(f.Prompts);
            Assert.Equal(1, f.Commits);
        }
        f.Connected = [after[1], after[0]];
        vm.Refresh();
        Assert.True(vm.RestorePreviousCommand.CanExecute(null));
        var restore = vm.RestorePreview;
        Assert.NotNull(restore);
        await vm.RestorePreviousCommand.ExecuteAsync(null);
        Assert.Contains(restore, f.Prompts[1]);
        Assert.Equal(["A1", "B2"], f.Stages.Skip(2).Select(d => d.DeviceName));
        Assert.True(vm.Monitors.Single(m => m.DeviceName == "A1").IsPrimary);
        Assert.Equal(1920, vm.Monitors.Single(m => m.DeviceName == "B2").X);
        Assert.Null(vm.RestorePreview);
        Assert.False(vm.RestorePreviousCommand.CanExecute(null));
        Assert.Equal(2, f.Recent.Items.Count);
    }

    [Fact]
    public async Task Position_InvalidDraftCannotReuseLastValidValueAndRestoreSurvivesCancelAndFailure()
    {
        var f = new Fixture();
        var vm = f.Open();
        vm.SelectedMonitor = vm.Monitors[1];
        vm.EditX = "-1920";
        vm.EditY = "-300";
        Assert.True(vm.ApplySelectedMonitorPositionCommand.CanExecute(null));
        vm.EditX = "-";
        Assert.False(vm.ApplySelectedMonitorPositionCommand.CanExecute(null));
        await vm.ApplySelectedMonitorPositionCommand.ExecuteAsync(null);
        Assert.Empty(f.Prompts);
        vm.EditX = "-1920";
        var preview = vm.PositionPreview;
        Assert.NotNull(preview);
        await vm.ApplySelectedMonitorPositionCommand.ExecuteAsync(null);
        Assert.Contains(preview, Assert.Single(f.Prompts));
        Assert.Equal((-1920, -300), (vm.SelectedMonitor!.X, vm.SelectedMonitor.Y));
        Assert.False(vm.ApplySelectedMonitorPositionCommand.CanExecute(null));
        var restore = vm.RestorePreview;
        f.Confirmed = false;
        await vm.RestorePreviousCommand.ExecuteAsync(null);
        Assert.Equal(1, f.Commits);
        Assert.Equal(restore, vm.RestorePreview);
        f.Confirmed = true;
        f.OnCommit = i => i == 2 ? -3 : 0;
        await vm.RestorePreviousCommand.ExecuteAsync(null);
        Assert.Contains("Rolled back", vm.LayoutWarning);
        Assert.Equal(restore, vm.RestorePreview);
        Assert.Single(f.Recent.Items);
        await vm.RestorePreviousCommand.ExecuteAsync(null);
        Assert.Null(vm.RestorePreview);
        Assert.Equal(1920, vm.SelectedMonitor.X);
        Assert.Empty(vm.LayoutWarning);
    }

    [Fact]
    public async Task Apply_UnplugDuringStagingDefersRecoveryUntilReconnect()
    {
        var f = new Fixture();
        var vm = f.Open();
        f.OnStage = i =>
        {
            if (i == 2) f.Connected = [Original[0]];
            return 0;
        };
        await vm.ApplyLayoutCommand.ExecuteAsync(null);
        Assert.Equal(2, f.Stages.Count);
        Assert.Equal(0, f.Commits);
        Assert.Empty(f.Recent.Items);
        Assert.Contains("before commit", vm.LayoutWarning);
        Assert.Contains("Rollback failed", vm.LayoutWarning);
        Assert.False(vm.RestorePreviousCommand.CanExecute(null));
        f.Connected = Original;
        vm.Refresh();
        Assert.Contains("pending", vm.RestorePreview);
        Assert.True(vm.RestorePreviousCommand.CanExecute(null));
        await vm.RestorePreviousCommand.ExecuteAsync(null);
        Assert.Equal(1, f.Commits);
        Assert.Empty(f.Pending);
        Assert.Empty(vm.LayoutWarning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Apply_RestartIsPendingAndCanBeOverwrittenByRestore(bool duringStage)
    {
        var f = new Fixture
        {
            OnStage = i => duringStage && i == 1 ? 1 : 0,
            OnCommit = i => !duringStage && i == 1 ? 1 : 0,
        };
        var vm = f.Open();
        await vm.ApplyLayoutCommand.ExecuteAsync(null);
        Assert.Contains("restart", vm.LayoutWarning);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Empty(f.Recent.Items);
        Assert.True(vm.RestorePreviousCommand.CanExecute(null));
        await vm.RestorePreviousCommand.ExecuteAsync(null);
        Assert.Empty(f.Pending);
        Assert.Null(vm.RestorePreview);
        Assert.Equal(1920, vm.Monitors[1].X);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Apply_MismatchAndReadbackErrorDoNotPublishSuccess(bool unreadable)
    {
        var f = new Fixture { IgnoreCommit = !unreadable };
        var vm = f.Open();
        f.OnRead = _ =>
        {
            if (unreadable && f.Commits > 0) throw new IOException("readback failed");
        };
        await vm.ApplyLayoutCommand.ExecuteAsync(null);
        Assert.Contains("Could not verify", vm.LayoutWarning);
        Assert.Contains(unreadable ? "readback failed" : "was expected", vm.LayoutWarning);
        Assert.Equal(StatusKind.Error, f.Status.Kind);
        Assert.Empty(f.Recent.Items);
        if (unreadable)
        {
            Assert.Empty(vm.Monitors);
            Assert.Null(vm.LastRefresh);
            Assert.Null(vm.LayoutPreview);
            Assert.Null(vm.RestorePreview);
            Assert.False(vm.ApplyLayoutCommand.CanExecute(null));
            Assert.False(vm.SaveCurrentLayoutCommand.CanExecute(null));
            Assert.Contains("readback failed", vm.ReadWarning);
        }
        f.OnRead = null;
        f.IgnoreCommit = false;
        vm.Refresh();
        Assert.Empty(vm.ReadWarning);
        Assert.True(vm.RestorePreviousCommand.CanExecute(null));
        await vm.RestorePreviousCommand.ExecuteAsync(null);
        Assert.True(vm.Monitors[0].IsPrimary);
        Assert.Empty(vm.LayoutWarning);
    }
}
