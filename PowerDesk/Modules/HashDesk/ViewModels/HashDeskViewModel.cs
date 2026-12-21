using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Modules.HashDesk.Models;
using PowerDesk.Modules.HashDesk.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace PowerDesk.Modules.HashDesk.ViewModels;

public sealed partial class HashDeskViewModel : ObservableObject
{
    private readonly ILogger _log;
    private readonly StatusService _status;
    private readonly RecentActionsService _recent;
    private readonly HashFileService _files;
    private CancellationTokenSource? _cts;
    private Progress<double>? _activeProgress;
    private int _completed;
    private HashTriple _textHashes;

    public ObservableCollection<HashResult> Results { get; } = new();

    /// <summary>Comparison of <see cref="ExpectedHash"/> against the selected file result.</summary>
    public HashMatchIndicator FileMatch { get; } = new();

    /// <summary>Comparison of <see cref="ExpectedHash"/> against the text hashes.</summary>
    public HashMatchIndicator TextMatch { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopySha256Command))]
    private HashResult? _selectedResult;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SelectFilesCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearResultsCommand))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private bool _isBusy;

    /// <summary>0..100 for the file currently being hashed.</summary>
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _isDiscovering;
    [ObservableProperty] private string _currentFileLabel = string.Empty;
    [ObservableProperty] private string _fileNote = string.Empty;
    [ObservableProperty] private string _expectedHash = string.Empty;
    [ObservableProperty] private string _inputText = string.Empty;
    [ObservableProperty] private string _textSha256 = string.Empty;
    [ObservableProperty] private string _textSha1 = string.Empty;
    [ObservableProperty] private string _textMd5 = string.Empty;

    public int ResultCount => Results.Count;
    public bool HasResults => Results.Count > 0;
    public bool ShowEmptyState => !IsBusy && Results.Count == 0;

    public HashDeskViewModel(ILogger log, StatusService status, RecentActionsService recent)
        : this(log, status, recent, new HashFileService(log)) { }

    internal HashDeskViewModel(ILogger log, StatusService status, RecentActionsService recent, HashFileService files)
    {
        _log = log;
        _status = status;
        _recent = recent;
        _files = files;
    }

    private bool IsIdle => !IsBusy;

    // IsBusy gates both entry points. A cancelled picker's worker may still be unwinding.
    [RelayCommand(CanExecute = nameof(IsIdle), AllowConcurrentExecutions = true)]
    private async Task SelectFilesAsync()
    {
        if (IsBusy) return;
        string[] files;
        try
        {
            var dlg = new OpenFileDialog
            {
                Multiselect = true,
                Filter = "All files|*.*",
                Title = "Select files to hash",
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() != true) return;
            files = dlg.FileNames;
        }
        catch (Exception ex)
        {
            _log.Error("Select files", ex);
            _status.Set("Could not open the file picker.", StatusKind.Warning);
            return;
        }
        await AddFilesAsync(files);
    }

    /// <summary>Both the picker and the drop handler start a batch on the UI thread.</summary>
    public async Task AddFilesAsync(IEnumerable<string>? paths)
    {
        if (IsBusy)
        {
            _status.Set("HashDesk is busy. Wait for it to finish or cancel first.", StatusKind.Warning);
            return;
        }

        using var operation = new CancellationTokenSource();
        var token = operation.Token;
        _cts = operation;
        _completed = 0;
        IsBusy = true;
        try
        {
            token.ThrowIfCancellationRequested();
            FileNote = string.Empty;
            CurrentFileLabel = "Finding files and reading checksums…";
            IsDiscovering = true;
            var drop = await _files.PrepareAsync(paths, token);
            token.ThrowIfCancellationRequested();
            IsDiscovering = false;
            FileNote = drop.Note;
            if (drop.Checksum is { } checksum)
            {
                if (checksum.FileName is not null) SelectedResult = null;
                ExpectedHash = checksum.Digest;
            }
            if (drop.Files.Count == 0)
            {
                _status.Set(drop.Note, drop.HasWarning ? StatusKind.Warning : StatusKind.Info);
                return;
            }

            var failed = 0;
            for (var i = 0; i < drop.Files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var file = drop.Files[i];
                CurrentFileLabel = $"Hashing {Path.GetFileName(file)} ({i + 1} of {drop.Files.Count})";
                Progress = 0;
                var progress = new Progress<double>();
                progress.ProgressChanged += ReportProgress;
                _activeProgress = progress;
                HashResult result;
                try
                {
                    result = await _files.ComputeFileAsync(file, token, progress);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    token.ThrowIfCancellationRequested();
                    failed++;
                    if (string.Equals(SelectedResult?.FilePath, file, StringComparison.OrdinalIgnoreCase))
                        SelectedResult = null;
                    _log.Error($"Hash file: {file}", ex);
                    continue;
                }

                token.ThrowIfCancellationRequested();
                RemoveExistingResult(result.FilePath);
                Results.Insert(0, result);
                if (drop.Checksum?.FileName is null || string.Equals(file, drop.Target, StringComparison.OrdinalIgnoreCase))
                    SelectedResult = result;
                _completed++;
                NotifyResultsChanged();
            }

            token.ThrowIfCancellationRequested();
            if (failed > 0)
                FileNote = $"Could not read {FileCount(failed)}. See logs. {drop.Note}".TrimEnd();
            if (_completed == 0)
            {
                _status.Set(FileNote, StatusKind.Error);
                return;
            }

            var summary = $"Hashed {FileCount(_completed)}.";
            _recent.Add("HashDesk", summary);
            _status.Set($"{summary} {FileNote}".TrimEnd(),
                failed > 0 || drop.HasWarning ? StatusKind.Warning : StatusKind.Success);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Cancel already released the page. A retry may now own the results and status.
        }
        catch (Exception ex)
        {
            _log.Error("Hash files", ex);
            _status.Set("Hashing failed. See logs.", StatusKind.Error);
        }
        finally
        {
            if (_cts == operation) FinishBatch();
        }
    }

    private static string FileCount(int count) => count == 1 ? "1 file" : $"{count} files";

    private void ReportProgress(object? sender, double fraction)
    {
        // Progress<T> posts to the UI context. A queued report may belong to an earlier file.
        if (sender == _activeProgress)
            Progress = Math.Clamp(fraction, 0, 1) * 100;
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel()
    {
        if (!IsBusy) return;
        _status.Set(_completed == 0 ? "Hashing cancelled." : $"Hashing cancelled after {FileCount(_completed)}.", StatusKind.Warning);
        CancelPending();
    }

    internal void CancelPending()
    {
        if (_cts is null) return;
        _cts.Cancel();
        FinishBatch();
    }

    private void FinishBatch()
    {
        _cts = null;
        _activeProgress = null;
        Progress = 0;
        CurrentFileLabel = string.Empty;
        IsDiscovering = false;
        IsBusy = false;
    }

    [RelayCommand]
    private void ComputeTextHash()
    {
        try
        {
            _textHashes = HashDeskLogic.ComputeText(InputText);
            TextSha256 = _textHashes.Sha256;
            TextSha1 = _textHashes.Sha1;
            TextMd5 = _textHashes.Md5;
            UpdateTextMatch();
            _status.Set("Text hashes updated (UTF-8, no BOM).", StatusKind.Success);
        }
        catch (Exception ex)
        {
            _log.Error("Hash text", ex);
            _status.Set("Could not hash the text.", StatusKind.Error);
        }
    }

    private bool HasSelectedResult => SelectedResult is not null;

    [RelayCommand(CanExecute = nameof(HasSelectedResult))]
    private void CopySha256(HashResult? result)
    {
        result ??= SelectedResult;
        if (result is null)
        {
            _status.Set("Select a hash result first.", StatusKind.Warning);
            return;
        }
        CopyText(result.Sha256, "SHA256 copied.");
    }

    /// <summary>Copies any digest passed as the command parameter (SHA256/SHA1/MD5 buttons).</summary>
    [RelayCommand]
    private void CopyHash(string? text) => CopyText(text ?? string.Empty, "Hash copied.");

    [RelayCommand]
    private void CopyTextSha256() => CopyText(TextSha256, "Text SHA256 copied.");

    private bool CanClear => !IsBusy && Results.Count > 0;

    [RelayCommand(CanExecute = nameof(CanClear))]
    private void ClearResults()
    {
        if (!CanClear) return;
        Results.Clear();
        SelectedResult = null;
        FileNote = string.Empty;
        NotifyResultsChanged();
        _status.Set("Hash results cleared.", StatusKind.Info);
    }

    partial void OnSelectedResultChanged(HashResult? value) => UpdateFileMatch();

    partial void OnExpectedHashChanged(string value)
    {
        UpdateFileMatch();
        UpdateTextMatch();
    }

    private void UpdateFileMatch()
    {
        var selected = SelectedResult;
        if (selected is null)
        {
            FileMatch.Clear();
            return;
        }
        FileMatch.Apply(HashDeskLogic.Compare(ExpectedHash, new HashTriple(selected.Sha256, selected.Sha1, selected.Md5)));
    }

    private void UpdateTextMatch()
    {
        if (string.IsNullOrEmpty(TextSha256))
        {
            TextMatch.Clear();
            return;
        }
        TextMatch.Apply(HashDeskLogic.Compare(ExpectedHash, _textHashes));
    }

    private void RemoveExistingResult(string path)
    {
        for (var i = Results.Count - 1; i >= 0; i--)
        {
            if (string.Equals(Results[i].FilePath, path, StringComparison.OrdinalIgnoreCase))
                Results.RemoveAt(i);
        }
    }

    private void NotifyResultsChanged()
    {
        OnPropertyChanged(nameof(ResultCount));
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ShowEmptyState));
        ClearResultsCommand.NotifyCanExecuteChanged();
    }

    private void CopyText(string text, string message)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            _status.Set("Nothing to copy.", StatusKind.Warning);
            return;
        }
        if (ClipboardService.TrySetText(text))
            _status.Set(message, StatusKind.Success);
        else
            _status.Set("Could not copy to clipboard (it is busy). Try again.", StatusKind.Warning);
    }
}
