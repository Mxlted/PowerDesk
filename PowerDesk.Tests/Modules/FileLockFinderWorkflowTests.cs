using System.ComponentModel;
using System.IO;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Modules.FileLockFinder.Models;
using PowerDesk.Modules.FileLockFinder.Services;
using PowerDesk.Modules.FileLockFinder.ViewModels;

namespace PowerDesk.Tests.Modules;

public sealed class FileLockFinderWorkflowTests
{
    private static readonly DateTime Started = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string Target = @"C:\fixture\document.txt";
    private static LockingProcessInfo Owner(DateTime? time, int pid = 2301, bool self = false, bool critical = false) => new()
    {
        ProcessId = pid, ProcessName = "Editor", StartTimeUtc = time, ObservedStartTimeUtc = time,
        IsCurrentProcess = self, IsCriticalSystemProcess = critical,
    };

    private static FileLockScanResult Result(params LockingProcessInfo[] owners)
        => new() { ResourceCount = 1, Processes = owners };

    private sealed class FakeProcess : ILockProcess
    {
        public int Id { get; set; } = 2301;
        public DateTime? StartTimeUtc { get; set; } = Started;
        public int Stops;
        public bool Disposed;
        public Task Exit = Task.CompletedTask;
        public Task StopAsync(CancellationToken timeout)
        {
            Stops++;
            return Exit.WaitAsync(timeout);
        }
        public void Dispose() => Disposed = true;
    }

    private sealed class Fixture : ILogger, IConfirmationService
    {
        public readonly StatusService Status = new();
        public readonly RecentActionsService Recent = new();
        public readonly FakeProcess Process = new();
        public readonly List<(string Path, CancellationToken Token)> Scans = [];
        public readonly List<int> Opened = [];
        public readonly List<string> Prompts = [];
        public bool Confirmed = true;
        public Action? DuringPrompt;
        public Exception? OpenError;
        public Func<string, CancellationToken, Task<FileLockScanResult>> Scan = (_, _) => Task.FromResult(Result(Owner(Started)));

        public FileLockFinderViewModel Open()
            => new(this, Status, Recent, new PermissionService(), this, (path, token) =>
            {
                Scans.Add((path, token));
                return Scan(path, token);
            }, pid =>
            {
                Opened.Add(pid);
                if (OpenError is not null) throw OpenError;
                return Process;
            }) { TargetPath = Target };

        public async Task<FileLockFinderViewModel> ScannedAsync()
        {
            var vm = Open();
            await vm.ScanCommand.ExecuteAsync(null);
            return vm;
        }

        public bool Confirm(string message, string title, bool destructive = false)
        {
            Assert.True(destructive);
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
    public async Task Scan_ChangedTargetDiscardsLateResult()
    {
        var pending = new TaskCompletionSource<FileLockScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new Fixture { Scan = (_, _) => pending.Task };
        var vm = f.Open();
        var first = vm.ScanCommand.ExecuteAsync(null);
        vm.TargetPath = Target + ".new";
        Assert.True(f.Scans[0].Token.IsCancellationRequested);
        pending.SetResult(Result(Owner(Started)));
        await first;

        Assert.Empty(vm.Processes);
        Assert.Null(vm.SelectedProcess);
        Assert.Null(vm.LastScan);
        Assert.Empty(f.Recent.Items);
        Assert.False(vm.StopProcessCommand.CanExecute(null));
    }

    [Fact]
    public async Task Scan_DropWhileBusyStartsNewScanAndIgnoresLateFailure()
    {
        var file = Path.GetTempFileName();
        try
        {
            var pending = new TaskCompletionSource<FileLockScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var f = new Fixture { Scan = (path, _) => path == Target ? pending.Task : Task.FromResult(Result(Owner(Started))) };
            var vm = f.Open();
            var old = vm.ScanCommand.ExecuteAsync(null);
            vm.SetTargetPathFromDrop(file);
            await vm.ScanCommand.ExecutionTask!;
            Assert.Equal([Target, file], f.Scans.Select(s => s.Path));
            Assert.True(f.Scans[0].Token.IsCancellationRequested);
            pending.SetException(new Win32Exception(5));
            await old;

            Assert.Equal(file, vm.TargetPath);
            Assert.Single(vm.Processes);
            Assert.Single(f.Recent.Items);
            Assert.Equal(StatusKind.Success, f.Status.Kind);
            Assert.True(vm.StopProcessCommand.CanExecute(null));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Scan_CancelAndRetrySamePathOldCompletionDoesNotReleaseBusyState()
    {
        var old = new TaskCompletionSource<FileLockScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource<FileLockScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new Fixture { Scan = (_, _) => old.Task };
        var vm = f.Open();
        var first = vm.ScanCommand.ExecuteAsync(null);
        Assert.True(vm.CanCancelScan);
        Assert.True(vm.CancelScanCommand.CanExecute(null));
        vm.CancelScanCommand.Execute(null);
        Assert.True(f.Scans[0].Token.IsCancellationRequested);
        Assert.Contains("cancelled", vm.EmptyStateText);
        Assert.True(vm.ScanCommand.CanExecute(null));
        f.Scan = (_, _) => retry.Task;
        var second = vm.ScanCommand.ExecuteAsync(null);
        old.SetResult(Result(Owner(Started)));
        await first;

        Assert.True(vm.IsScanning);
        Assert.Empty(vm.Processes);
        Assert.Empty(f.Recent.Items);
        Assert.False(vm.ScanCommand.CanExecute(null));
        retry.SetResult(Result());
        await second;
        Assert.False(vm.IsScanning);
        Assert.Single(f.Recent.Items);
        Assert.True(vm.ShowEmptyState);
    }

    [Fact]
    public async Task Scan_FailureAndChangingTargetClearPriorResultsAndSelection()
    {
        var f = new Fixture();
        var vm = await f.ScannedAsync();
        f.Scan = (_, _) => throw new FileNotFoundException();
        await vm.ScanCommand.ExecuteAsync(null);
        Assert.Null(vm.LastScan);
        Assert.Empty(vm.Processes);
        Assert.Null(vm.SelectedProcess);
        Assert.Contains("does not exist", vm.EmptyStateText);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Single(f.Recent.Items);

        f.Scan = (_, _) => Task.FromResult(Result(Owner(Started)));
        await vm.ScanCommand.ExecuteAsync(null);
        Assert.True(vm.StopProcessCommand.CanExecute(null));
        vm.TargetPath = string.Empty;
        Assert.False(vm.ScanCommand.CanExecute(null));
        Assert.Null(vm.LastScan);
        Assert.Empty(vm.Processes);
        Assert.Empty(vm.ScanScopeLabel);
        Assert.False(vm.CopyProcessIdCommand.CanExecute(null));
        Assert.False(vm.StopProcessCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scan_PartialWarningWithOrWithoutResultsClearsOnCompleteRetry(bool found)
    {
        var partial = new FileLockScanResult
        {
            IsFolder = true, ResourceCount = found ? 1 : 0, UnreadableFolders = 1,
            Processes = found ? [Owner(Started)] : [],
        };
        var f = new Fixture { Scan = (_, _) => Task.FromResult(partial) };
        var vm = await f.ScannedAsync();
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.True(vm.IsPartial);
        Assert.Contains("Could not read one folder", vm.ScanScopeLabel);
        Assert.DoesNotContain("contains no files", vm.ScanScopeLabel);
        Assert.Contains("incomplete", vm.EmptyStateText);
        Assert.Equal(found, vm.HasProcesses);
        Assert.Contains("Partially", f.Recent.Items.Single().Description);

        f.Scan = (_, _) => Task.FromResult(Result());
        await vm.ScanCommand.ExecuteAsync(null);
        Assert.False(vm.IsPartial);
        Assert.DoesNotContain("Partial", vm.ScanScopeLabel);
        Assert.Equal("No locking processes found.", vm.EmptyStateText);
        Assert.Equal(StatusKind.Success, f.Status.Kind);
    }

    [Fact]
    public async Task Rescan_OnlyRetainsSelectionForSameIdentity()
    {
        var f = new Fixture { Scan = (_, _) => Task.FromResult(Result(Owner(Started), Owner(Started, 55))) };
        var vm = await f.ScannedAsync();
        vm.SelectedProcess = vm.Processes.Single(p => p.ProcessId == 2301);
        await vm.ScanCommand.ExecuteAsync(null);
        Assert.Equal(2301, vm.SelectedProcess?.ProcessId);
        f.Scan = (_, _) => Task.FromResult(Result(Owner(Started.AddTicks(1))));
        await vm.ScanCommand.ExecuteAsync(null);
        Assert.Null(vm.SelectedProcess);
        Assert.False(vm.StopProcessCommand.CanExecute(null));
    }

    [Fact]
    public async Task Stop_UnknownStartTimeIsDisabled()
    {
        var rows = new[]
        {
            Owner(null),
            new LockingProcessInfo { ProcessId = 44, StartTimeUtc = Started },
            new LockingProcessInfo { ProcessId = 45, ObservedStartTimeUtc = Started },
            new LockingProcessInfo { ProcessId = 46, StartTimeUtc = Started, ObservedStartTimeUtc = Started.AddTicks(1) },
            Owner(Started, self: true),
        };
        var f = new Fixture { Scan = (_, _) => Task.FromResult(Result(rows)) };
        var vm = await f.ScannedAsync();
        Assert.Equal(rows.Length, vm.ProcessCount);
        foreach (var row in vm.Processes)
        {
            vm.SelectedProcess = row;
            Assert.False(vm.StopProcessCommand.CanExecute(null));
            await vm.StopProcessCommand.ExecuteAsync(null);
        }
        Assert.Empty(f.Prompts);
        Assert.Empty(f.Opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_CancelOrChangeTargetDuringPromptNeverOpensProcess(bool changeTarget)
    {
        var f = new Fixture { Confirmed = changeTarget };
        var vm = await f.ScannedAsync();
        if (changeTarget) f.DuringPrompt = () => vm.TargetPath += ".new";
        await vm.StopProcessCommand.ExecuteAsync(null);
        var message = Assert.Single(f.Prompts);
        Assert.Contains(Target, message);
        Assert.Contains("Editor (PID 2301)", message);
        Assert.Contains(Started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), message);
        Assert.Single(f.Scans);
        Assert.Empty(f.Opened);
        Assert.Equal(!changeTarget, vm.HasProcesses);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("retarget")]
    [InlineData("shutdown")]
    public async Task Stop_CancelPendingRecheckSuppressesLateOwner(string action)
    {
        var f = new Fixture();
        var vm = await f.ScannedAsync();
        var pending = new TaskCompletionSource<FileLockScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Scan = (_, _) => pending.Task;
        var stop = vm.StopProcessCommand.ExecuteAsync(null);
        Assert.True(vm.CanCancelScan);
        if (action == "cancel") vm.CancelScanCommand.Execute(null);
        if (action == "retarget") vm.TargetPath += ".new";
        if (action == "shutdown") vm.InvalidateScan();
        pending.SetResult(Result(Owner(Started)));
        await stop;
        Assert.True(f.Scans[1].Token.IsCancellationRequested);
        Assert.Empty(f.Opened);
        Assert.Empty(vm.Processes);
        Assert.Single(f.Recent.Items);
    }

    [Theory]
    [InlineData("released")]
    [InlineData("reused")]
    [InlineData("unknown")]
    [InlineData("unreadable")]
    [InlineData("self")]
    [InlineData("critical")]
    [InlineData("other")]
    public async Task Stop_RequiresSameVerifiedLockOwnerAfterConfirmation(string change)
    {
        var f = new Fixture();
        var vm = await f.ScannedAsync();
        var fresh = change switch
        {
            "released" => Result(),
            "reused" => Result(Owner(Started.AddTicks(1))),
            "unknown" => Result(Owner(null)),
            "unreadable" => Result(new LockingProcessInfo { ProcessId = 2301, StartTimeUtc = Started }),
            "self" => Result(Owner(Started, self: true)),
            "critical" => Result(Owner(Started, critical: true)),
            _ => Result(Owner(Started, 897)),
        };
        f.Scan = (_, _) => Task.FromResult(fresh);
        await vm.StopProcessCommand.ExecuteAsync(null);
        Assert.Equal(2, f.Scans.Count);
        Assert.Empty(f.Opened);
        Assert.Equal(fresh.Processes, vm.Processes);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Contains("Nothing was stopped", f.Status.Message);
        Assert.Single(f.Recent.Items);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("other")]
    [InlineData("reused")]
    public async Task Stop_LastHandleCheckRejectsUnknownOrChangedIdentity(string change)
    {
        var f = new Fixture();
        var vm = await f.ScannedAsync();
        if (change == "unknown") f.Process.StartTimeUtc = null;
        if (change == "other") f.Process.Id++;
        if (change == "reused") f.Process.StartTimeUtc = Started.AddTicks(1);
        await vm.StopProcessCommand.ExecuteAsync(null);
        Assert.Equal([2301], f.Opened);
        Assert.Equal(0, f.Process.Stops);
        Assert.True(f.Process.Disposed);
        Assert.Equal(3, f.Scans.Count);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Contains("Nothing was stopped", f.Status.Message);
        Assert.Single(f.Recent.Items);
    }

    [Fact]
    public async Task Stop_ConfirmedExitRefreshesSamePathAndKeepsStopOutcome()
    {
        var f = new Fixture();
        var vm = await f.ScannedAsync();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Process.Exit = exit.Task;
        var stop = vm.StopProcessCommand.ExecuteAsync(null);
        Assert.True(vm.IsStopping);
        Assert.False(vm.CanCancelScan);
        Assert.False(vm.CancelScanCommand.CanExecute(null));
        Assert.False(vm.ScanCommand.CanExecute(null));
        Assert.Equal(1, f.Process.Stops);
        Assert.Single(f.Recent.Items);
        f.Scan = (_, _) => Task.FromResult(Result());
        exit.SetResult();
        await stop;

        Assert.Equal([Target, Target, Target], f.Scans.Select(s => s.Path));
        Assert.Equal([2301], f.Opened);
        Assert.True(f.Process.Disposed);
        Assert.Empty(vm.Processes);
        Assert.True(vm.ScanCommand.CanExecute(null));
        Assert.Equal("Stopped Editor.", f.Status.Message);
        Assert.Equal("Stopped Editor (PID 2301).", f.Recent.Items[0].Description);
    }

    [Theory]
    [InlineData("timeout", StatusKind.Warning)]
    [InlineData("denied", StatusKind.Error)]
    [InlineData("exited", StatusKind.Info)]
    public async Task Stop_UnconfirmedExitRescansWithoutSuccessHistory(string failure, StatusKind kind)
    {
        var f = new Fixture();
        var vm = await f.ScannedAsync();
        if (failure == "timeout") f.Process.Exit = Task.FromCanceled(new CancellationToken(true));
        if (failure == "denied") f.OpenError = new Win32Exception(5);
        if (failure == "exited") f.OpenError = new ArgumentException();
        await vm.StopProcessCommand.ExecuteAsync(null);
        Assert.Equal(3, f.Scans.Count);
        Assert.Equal(failure == "timeout" ? 1 : 0, f.Process.Stops);
        Assert.Single(f.Recent.Items);
        Assert.Equal(kind, f.Status.Kind);
        Assert.True(vm.ScanCommand.CanExecute(null));
    }

    [Fact]
    public async Task Stop_FollowUpPartialResultKeepsWarningAlongsideConfirmedExit()
    {
        var f = new Fixture();
        var vm = await f.ScannedAsync();
        f.Scan = (_, _) => Task.FromResult(f.Process.Stops == 0
            ? Result(Owner(Started))
            : new FileLockScanResult { IsFolder = true, UnreadableFolders = 1 });
        await vm.StopProcessCommand.ExecuteAsync(null);

        Assert.True(vm.IsPartial);
        Assert.Contains("No files could be checked", vm.EmptyStateText);
        Assert.Contains("Stopped Editor.", f.Status.Message);
        Assert.Contains("incomplete", f.Status.Message);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_CancellingTheFollowUpScanKeepsTheProcessOutcome(bool exited)
    {
        var f = new Fixture();
        var vm = await f.ScannedAsync();
        if (!exited) f.Process.Exit = Task.FromCanceled(new CancellationToken(true));
        var refresh = new TaskCompletionSource<FileLockScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Scan = (_, _) => f.Process.Stops == 0 ? Task.FromResult(Result(Owner(Started))) : refresh.Task;
        var stop = vm.StopProcessCommand.ExecuteAsync(null);
        Assert.Equal(3, f.Scans.Count);
        Assert.True(vm.CanCancelScan);
        vm.CancelScanCommand.Execute(null);
        refresh.SetResult(Result(Owner(Started)));
        await stop;

        Assert.True(f.Scans[2].Token.IsCancellationRequested);
        Assert.Empty(vm.Processes);
        Assert.Contains("cancelled", vm.EmptyStateText);
        Assert.Contains(exited ? "Stopped Editor." : "exit was not confirmed", f.Status.Message);
        Assert.Equal(exited ? StatusKind.Success : StatusKind.Warning, f.Status.Kind);
        Assert.Equal(exited ? 2 : 1, f.Recent.Items.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_RecheckOrRescanFailureDoesNotLeaveActionableRows(bool beforeStop)
    {
        var f = new Fixture();
        var vm = await f.ScannedAsync();
        f.Scan = (_, _) => beforeStop || f.Process.Stops != 0
            ? throw new Win32Exception(87) : Task.FromResult(Result(Owner(Started)));
        await vm.StopProcessCommand.ExecuteAsync(null);
        Assert.Empty(vm.Processes);
        Assert.False(vm.StopProcessCommand.CanExecute(null));
        Assert.Equal(beforeStop ? 0 : 1, f.Process.Stops);
        Assert.Equal(!beforeStop, f.Status.Message.Contains("Stopped Editor."));
        Assert.Contains("Restart Manager", f.Status.Message);
        Assert.Equal(StatusKind.Error, f.Status.Kind);
    }
}
