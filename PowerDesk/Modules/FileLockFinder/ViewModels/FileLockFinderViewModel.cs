using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Modules.FileLockFinder.Models;
using PowerDesk.Modules.FileLockFinder.Services;
using DialogResult = System.Windows.Forms.DialogResult;
using FolderBrowserDialog = System.Windows.Forms.FolderBrowserDialog;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace PowerDesk.Modules.FileLockFinder.ViewModels;

public sealed partial class FileLockFinderViewModel : ObservableObject
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger _log;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly PermissionService _permissions;
    private readonly IConfirmationService _confirm;
    private readonly Func<string, CancellationToken, Task<FileLockScanResult>> _scan;
    private readonly Func<int, ILockProcess> _openProcess;
    private CancellationTokenSource? _operation;
    private bool _refreshingAfterStop;

    public ObservableCollection<LockingProcessInfo> Processes { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    private string _targetPath = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyProcessIdCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenProcessLocationCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopProcessCommand))]
    private LockingProcessInfo? _selectedProcess;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopProcessCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelScanCommand))]
    [NotifyPropertyChangedFor(nameof(CanCancelScan))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelScanCommand))]
    [NotifyPropertyChangedFor(nameof(CanCancelScan))]
    private bool _isStopping;

    [ObservableProperty] private bool _isPartial;
    [ObservableProperty] private DateTime? _lastScan;
    [ObservableProperty] private string _scanScopeLabel = string.Empty;
    [ObservableProperty] private string _emptyStateText = "Choose a file or folder, then press Scan.";

    public bool IsAdmin => _permissions.IsAdministrator;
    public int ProcessCount => Processes.Count;
    public bool HasProcesses => Processes.Count > 0;
    public bool ShowEmptyState => !IsScanning && Processes.Count == 0;
    public bool CanCancelScan => IsScanning && !IsStopping;

    public FileLockFinderViewModel(
        ILogger log,
        StatusService status,
        RecentActionsService recent,
        PermissionService permissions,
        IConfirmationService confirm)
        : this(log, status, recent, permissions, confirm,
            (path, token) => Task.Run(() => new RestartManagerService().FindLockingProcesses(path, token), token),
            pid => new LockProcess(pid))
    {
    }

    internal FileLockFinderViewModel(ILogger log, StatusService status, RecentActionsService recent,
        PermissionService permissions, IConfirmationService confirm,
        Func<string, CancellationToken, Task<FileLockScanResult>> scan, Func<int, ILockProcess> openProcess)
    {
        _log = log;
        _status = status;
        _recent = recent;
        _permissions = permissions;
        _confirm = confirm;
        _scan = scan;
        _openProcess = openProcess;
    }

    public void SetTargetPathFromDrop(string path) => SetTargetPathsFromDrop([path]);

    /// <summary>
    /// Accepts a full drag-drop payload. Only one target can be scanned at a time, so the first
    /// existing path wins and the user is told how many other items were ignored.
    /// </summary>
    public void SetTargetPathsFromDrop(IEnumerable<string>? paths)
    {
        if (IsStopping) return;
        var (target, ignored) = FileLockLogic.PickDropTarget(paths, p => File.Exists(p) || Directory.Exists(p));
        if (target is null)
        {
            _status.Set("Dropped items are not files or folders on disk.", StatusKind.Warning);
            return;
        }

        TargetPath = target;
        var kind = Directory.Exists(target) ? "Folder" : "File";
        _status.Set(ignored > 0
            ? $"{kind} path loaded. {ignored} other dropped item(s) ignored: one target at a time."
            : $"{kind} path loaded.", StatusKind.Info);

        if (ScanCommand.CanExecute(null)) ScanCommand.Execute(null);
    }

    [RelayCommand]
    private void SelectFile()
    {
        try
        {
            var dlg = new OpenFileDialog
            {
                Filter = "All files|*.*",
                Title = "Select a locked file",
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() == true) TargetPath = dlg.FileName;
        }
        catch (Exception ex)
        {
            _log.Error("Select file", ex);
            _status.Set("Could not open the file picker.", StatusKind.Warning);
        }
    }

    [RelayCommand]
    private void SelectFolder()
    {
        try
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "Select a folder to inspect",
                UseDescriptionForTitle = true,
            };
            if (dlg.ShowDialog() == DialogResult.OK) TargetPath = dlg.SelectedPath;
        }
        catch (Exception ex)
        {
            _log.Error("Select folder", ex);
            _status.Set("Could not open the folder picker.", StatusKind.Warning);
        }
    }

    private bool CanScan => !IsScanning && !string.IsNullOrWhiteSpace(TargetPath);

    partial void OnTargetPathChanged(string value)
    {
        if (!_refreshingAfterStop && (IsScanning || LastScan is not null))
            _status.Set("Target changed. Scan again to check the current path.");
        InvalidateScan();
        ClearResults("Choose a file or folder, then press Scan.");
    }

    internal void InvalidateScan()
    {
        var previous = _operation;
        EndScan();
        previous?.Cancel();
    }

    private void EndScan()
    {
        _operation = null;
        _refreshingAfterStop = false;
        IsStopping = false;
        IsScanning = false;
    }

    [RelayCommand(CanExecute = nameof(CanCancelScan))]
    private void CancelScan()
    {
        if (!CanCancelScan) return;
        if (!_refreshingAfterStop) _status.Set("Scan cancelled.");
        InvalidateScan();
        ClearResults("Scan cancelled. Press Scan to try again.");
    }

    private void ClearResults(string message)
    {
        SelectedProcess = null;
        Processes.Clear();
        LastScan = null;
        ScanScopeLabel = string.Empty;
        IsPartial = false;
        EmptyStateText = message;
        NotifyProcessesChanged();
    }

    // A cancelled native call can still be unwinding when a new target is dropped.
    [RelayCommand(CanExecute = nameof(CanScan), AllowConcurrentExecutions = true)]
    private Task ScanAsync() => CanScan ? RunScanAsync() : Task.CompletedTask;

    private async Task RunScanAsync(LockingProcessInfo? stop = null)
    {
        var path = TargetPath.Trim();
        var previous = SelectedProcess;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        var token = operation.Token;
        IsScanning = true;
        ClearResults(string.Empty);
        ScanScopeLabel = stop is null ? "Scanning for lock owners…" : $"Checking whether {stop.DisplayName} still holds the lock…";
        (string Message, StatusKind Kind)? outcome = null;
        try
        {
            var result = await _scan(path, token);
            token.ThrowIfCancellationRequested();
            if (stop is not null)
            {
                var owner = result.Processes.FirstOrDefault(p => FileLockLogic.SameOwner(p, stop));
                if (owner is not { CanStop: true } || owner.IsCriticalSystemProcess != stop.IsCriticalSystemProcess)
                {
                    outcome = ("Could not verify the same lock owner. Nothing was stopped.", StatusKind.Warning);
                }
                else
                {
                    IsStopping = true;
                    ScanScopeLabel = $"Waiting for {owner.DisplayName} to exit…";
                    var stopped = await TryStopAsync(owner);
                    token.ThrowIfCancellationRequested();
                    // A later cancellation only cancels the refresh. Report the process outcome now.
                    outcome = stopped;
                    _status.Set(stopped.Message, stopped.Kind);
                    _refreshingAfterStop = true;
                    IsStopping = false;
                    ScanScopeLabel = "Refreshing lock owners…";
                    result = await _scan(path, token);
                    token.ThrowIfCancellationRequested();
                }
            }

            ShowResults(result, previous);
            ReportScan(path, outcome);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // A newer target or explicit cancellation already replaced this scan's UI.
        }
        catch (Exception ex)
        {
            var (message, kind) = ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => ("That path does not exist.", StatusKind.Warning),
                UnauthorizedAccessException => ("Access denied. Choose a path you can read.", StatusKind.Warning),
                Win32Exception => ($"Restart Manager reported an error. {ex.Message}", StatusKind.Error),
                _ => ("Lock scan failed. See logs.", StatusKind.Error),
            };
            if (kind == StatusKind.Error) _log.Error("File lock scan", ex);
            ClearResults(message);
            _status.Set(outcome is { } action ? $"{action.Message} {message}" : message,
                outcome?.Kind == StatusKind.Error ? StatusKind.Error : kind);
        }
        finally
        {
            if (_operation == operation) EndScan();
        }
    }

    private void ShowResults(FileLockScanResult result, LockingProcessInfo? previous)
    {
        foreach (var item in FileLockLogic.Sort(result.Processes)) Processes.Add(item);
        SelectedProcess = previous is null
            ? Processes.FirstOrDefault()
            : Processes.FirstOrDefault(p => FileLockLogic.SameOwner(p, previous));
        LastScan = DateTime.Now;
        IsPartial = result.IsPartial;
        ScanScopeLabel = FileLockLogic.BuildScopeLabel(result);
        EmptyStateText = result switch
        {
            { IsPartial: true, ResourceCount: 0 } => "The scan was incomplete. No files could be checked.",
            { IsPartial: true } => "The scan was incomplete. No lock owners found in the files checked.",
            _ => "No locking processes found.",
        };
        NotifyProcessesChanged();
    }

    private void ReportScan(string path, (string Message, StatusKind Kind)? outcome)
    {
        if (outcome is { } action)
        {
            var message = IsPartial ? $"{action.Message} The scan was incomplete." : action.Message;
            _status.Set(message, IsPartial && action.Kind != StatusKind.Error ? StatusKind.Warning : action.Kind);
            return;
        }

        var verb = IsPartial ? "Partially scanned" : "Scanned";
        _recent.Add("FileLockFinder", $"{verb} {Path.GetFileName(Path.TrimEndingDirectorySeparator(path))}.");
        if (IsPartial)
            _status.Set("Partial scan. Some lock owners may be missing.", StatusKind.Warning);
        else
            _status.Set(ProcessCount switch
            {
                0 => EmptyStateText,
                1 => "Found one locking process.",
                _ => $"Found {ProcessCount} locking processes.",
            }, StatusKind.Success);
    }

    private bool HasSelection => SelectedProcess is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CopyProcessId()
    {
        if (SelectedProcess is null)
        {
            _status.Set("Select a process first.", StatusKind.Warning);
            return;
        }
        if (ClipboardService.TrySetText(SelectedProcess.ProcessId.ToString()))
            _status.Set("Process ID copied.", StatusKind.Success);
        else
            _status.Set("Could not copy process ID (clipboard is busy). Try again.", StatusKind.Warning);
    }

    private bool CanOpenLocation => !string.IsNullOrWhiteSpace(SelectedProcess?.ProcessPath);

    [RelayCommand(CanExecute = nameof(CanOpenLocation))]
    private void OpenProcessLocation()
    {
        var path = SelectedProcess?.ProcessPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _status.Set("Process location is unavailable.", StatusKind.Warning);
            return;
        }
        try
        {
            using var explorer = Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (Exception ex)
        {
            _log.Error("Open process location", ex);
            _status.Set("Could not open process location.", StatusKind.Warning);
        }
    }

    private bool CanStop => CanScan && SelectedProcess is { CanStop: true } selected && Processes.Contains(selected);

    [RelayCommand(CanExecute = nameof(CanStop), AllowConcurrentExecutions = true)]
    private async Task StopProcessAsync()
    {
        if (!CanStop || SelectedProcess is not { } selected) return;
        var path = TargetPath.Trim();
        var risk = selected.IsCriticalSystemProcess ? ProcessRisk.Critical : ProcessRisk.None;
        var title = risk == ProcessRisk.Critical ? "Stop a Windows system process?" : "Stop locking process";
        var message = FileLockLogic.BuildStopConfirmation(selected, risk, path);
        var confirmed = _confirm.Confirm(message, title, "Stop process", destructive: true);

        // Modal dialogs can pump dispatcher work. The selection must still be the reviewed row.
        if (!CanStop || selected != SelectedProcess || path != TargetPath.Trim()) return;
        if (confirmed) await RunScanAsync(selected);
        else _status.Set("Stop cancelled.");
    }

    private async Task<(string Message, StatusKind Kind)> TryStopAsync(LockingProcessInfo owner)
    {
        try
        {
            using var process = _openProcess(owner.ProcessId);
            if (process.Id != owner.ProcessId || !FileLockLogic.SameStartTime(process.StartTimeUtc, owner.StartTimeUtc))
                return ("The process identity could not be verified. Nothing was stopped.", StatusKind.Warning);

            using var timeout = new CancellationTokenSource(StopTimeout);
            await process.StopAsync(timeout.Token);
            _recent.Add("FileLockFinder", $"Stopped {owner.DisplayName} (PID {owner.ProcessId}).");
            return ($"Stopped {owner.DisplayName}.", StatusKind.Success);
        }
        catch (OperationCanceledException)
        {
            return ("Stop requested. The process exit was not confirmed.", StatusKind.Warning);
        }
        catch (ArgumentException)
        {
            return ("The process already exited.", StatusKind.Info);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            _log.Error("Stop locking process (access denied)", ex);
            return (IsAdmin ? "Access denied. Windows may protect this process."
                : "Access denied. Administrator rights may be required.", StatusKind.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Stop locking process", ex);
            return ("Could not confirm that the process stopped. Check the refreshed results.", StatusKind.Error);
        }
    }

    [RelayCommand]
    private void RelaunchAsAdmin() => _permissions.RequestElevation(_status);

    private void NotifyProcessesChanged()
    {
        OnPropertyChanged(nameof(ProcessCount));
        OnPropertyChanged(nameof(HasProcesses));
        OnPropertyChanged(nameof(ShowEmptyState));
        StopProcessCommand.NotifyCanExecuteChanged();
    }
}
