using System.Collections.Concurrent;
using System.IO;
using System.Text;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Modules.HashDesk.Services;
using PowerDesk.Modules.HashDesk.ViewModels;

namespace PowerDesk.Tests.Modules;

public sealed class HashDeskWorkflowTests : IDisposable, ILogger
{
    private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private const string AbcSha1 = "a9993e364706816aba3e25717850c26c9cd0d89d";
    private const string AbcMd5 = "900150983cd24fb0d6963f7d28e17f72";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("PowerDeskHash-");
    private readonly StatusService _status = new();
    private readonly RecentActionsService _recent = new();
    private readonly List<string> _errors = [];

    public void Dispose() => _folder.Delete(recursive: true);
    string ILogger.LogFilePath => string.Empty;
    void ILogger.Info(string message) { }
    void ILogger.Warn(string message) { }
    void ILogger.Error(string message, Exception? ex) => _errors.Add(message);

    private string Write(string name, string content)
    {
        var path = Path.Combine(_folder.FullName, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task EmptyFolderAndMissingPath_ReportDifferentWarnings()
    {
        var vm = new HashDeskViewModel(this, _status, _recent);
        var nested = _folder.CreateSubdirectory("nested");
        File.WriteAllText(Path.Combine(nested.FullName, "nested.bin"), "abc");
        await vm.AddFilesAsync([_folder.FullName]);
        Assert.Contains("No top-level files", vm.FileNote);
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.True(vm.ShowEmptyState);

        await vm.AddFilesAsync([Path.Combine(_folder.FullName, "missing")]);
        Assert.Contains("Could not fully read", vm.FileNote);
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Empty(vm.Results);
        Assert.Empty(_recent.Items);
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData(".sha256", AbcSha256 + " *./Mý file.txt", "SHA256")]
    [InlineData(".sha1sum", AbcSha1 + "  Mý file.txt", "SHA1")]
    [InlineData(".MD5", "MD5 (Mý file.txt) = " + AbcMd5, "MD5")]
    [InlineData(".checksum", "Mý file.txt: " + AbcSha256, "SHA256")]
    public async Task SidecarAlone_HashesNamedSiblingAndMatchesTheFirstDigest(string ext, string line, string algorithm)
    {
        var vm = new HashDeskViewModel(this, _status, _recent);
        var file = Write("Mý file.txt", "abc");
        var sidecar = Path.Combine(_folder.FullName, "sums" + ext);
        File.WriteAllText(sidecar, $"# test\r\n{line}\r\n{AbcMd5}  ignored.bin",
            ext == ".checksum" ? Encoding.Unicode : Encoding.UTF8);
        await vm.AddFilesAsync([sidecar]);

        var row = Assert.Single(vm.Results);
        Assert.Same(row, vm.SelectedResult);
        Assert.Equal(file, row.FilePath);
        Assert.Equal(3, row.SizeBytes);
        Assert.Equal((AbcSha256, AbcSha1, AbcMd5), (row.Sha256, row.Sha1, row.Md5));
        Assert.Equal($"Matches {algorithm}", vm.FileMatch.Label);
        Assert.Equal(StatusKind.Success, _status.Kind);
        Assert.Contains(Path.GetFileName(sidecar), vm.FileNote);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task ExplicitSidecarBeatsFolderChecksumAndKeepsNamedRowSelected()
    {
        var vm = new HashDeskViewModel(this, _status, _recent);
        var file = Write("a.txt", "abc");
        var other = Write("b.txt", "xyz");
        var nested = _folder.CreateSubdirectory("nested");
        File.WriteAllText(Path.Combine(nested.FullName, "folder.md5"), AbcMd5);
        var chosen = Write("chosen.sha1", $"{AbcSha1}  a.txt");
        var ignored = Write("ignored.sha256", AbcSha256);
        await vm.AddFilesAsync([nested.FullName, file, chosen, ignored, other, file]);

        Assert.Equal(2, vm.ResultCount);
        Assert.Equal(file, vm.SelectedResult?.FilePath);
        Assert.Equal("Matches SHA1", vm.FileMatch.Label);
        Assert.Contains("Skipped 2", vm.FileNote);
        Assert.Single(_recent.Items);

        File.WriteAllText(file, "xyz");
        await vm.AddFilesAsync([chosen, file]);
        Assert.Equal(2, vm.ResultCount);
        Assert.Equal("Does not match SHA1", vm.FileMatch.Label);
        Assert.DoesNotContain("Skipped", vm.FileNote);
        Assert.Equal(2, _recent.Items.Count);
        vm.ClearResultsCommand.Execute(null);
        Assert.True(vm.ShowEmptyState);
        Assert.Empty(vm.FileMatch.Label);
        Assert.Empty(vm.FileNote);
        Assert.Equal(AbcSha1, vm.ExpectedHash);
    }

    [Fact]
    public async Task FolderOnly_DeduplicatesNamedSiblingAndExcludesNestedFiles()
    {
        var vm = new HashDeskViewModel(this, _status, _recent);
        var file = Write("data.txt", "abc");
        Write("data.md5", AbcMd5 + " *data.txt");
        File.WriteAllText(Path.Combine(_folder.CreateSubdirectory("sub").FullName, "extra.txt"), "xyz");
        await vm.AddFilesAsync([_folder.FullName, _folder.FullName]);

        Assert.Equal(file, Assert.Single(vm.Results).FilePath);
        Assert.Equal(AbcMd5, vm.ExpectedHash);
        Assert.True(vm.FileMatch.IsMatch);
        Assert.Contains("Hashed 1", _status.Message);
    }

    [Theory]
    [InlineData("missing.txt")]
    [InlineData("../data.txt")]
    [InlineData(@"sub\data.txt")]
    [InlineData("data.md5")]
    [InlineData("data.txt:stream")]
    public async Task UnavailableOrNonSiblingName_DoesNotCompareAnUnrelatedRow(string name)
    {
        var vm = new HashDeskViewModel(this, _status, _recent);
        await vm.AddFilesAsync([Write("data.txt", "abc")]);
        await vm.AddFilesAsync([Write("data.md5", $"{AbcMd5} *{name}"), Write("other.bin", "abc")]);

        Assert.Equal(AbcMd5, vm.ExpectedHash);
        Assert.Equal(2, vm.ResultCount);
        Assert.Null(vm.SelectedResult);
        Assert.Empty(vm.FileMatch.Label);
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Contains("named file", vm.FileNote);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("oversize")]
    [InlineData("locked")]
    public async Task UnreadableChecksum_PreservesInputAndReportsWarningAlongsideGoodFiles(string reason)
    {
        var vm = new HashDeskViewModel(this, _status, _recent) { ExpectedHash = AbcSha1 };
        var chosen = Write("first.md5", reason switch
        {
            "invalid" => "# no digest here",
            "oversize" => AbcMd5.PadRight(HashFileService.MaxChecksumBytes + 1),
            _ => AbcMd5,
        });
        using var locked = reason == "locked" ? File.Open(chosen, FileMode.Open, FileAccess.Read, FileShare.None) : null;

        await vm.AddFilesAsync([chosen, Write("second.md5", AbcMd5), Write("data.txt", "abc")]);
        Assert.Equal(AbcSha1, vm.ExpectedHash);
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Contains("first.md5", vm.FileNote);
        Assert.Contains("Skipped 1", vm.FileNote);
        Assert.True(vm.FileMatch.IsMatch);
        Assert.Single(vm.Results);
        Assert.Equal(reason == "locked" ? 1 : 0, _errors.Count);
    }

    [Fact]
    public async Task BareDigestAtSizeLimit_UpdatesTextComparisonWithoutHashingTheChecksum()
    {
        var vm = new HashDeskViewModel(this, _status, _recent) { InputText = "abc" };
        vm.ComputeTextHashCommand.Execute(null);
        await vm.AddFilesAsync([Write("sums.hash", AbcSha256.ToUpperInvariant().PadRight(HashFileService.MaxChecksumBytes))]);

        Assert.Equal(AbcSha256, vm.ExpectedHash);
        Assert.True(vm.TextMatch.IsMatch);
        Assert.Empty(vm.Results);
        Assert.Empty(_recent.Items);
        Assert.Equal(StatusKind.Info, _status.Kind);
    }

    [Fact]
    public async Task FailedRehash_CannotLeaveOldMatchSelectedAndOtherFilesStillWork()
    {
        var vm = new HashDeskViewModel(this, _status, _recent) { ExpectedHash = AbcSha256 };
        var file = Write("locked.bin", "abc");
        await vm.AddFilesAsync([file]);
        Assert.True(vm.FileMatch.IsMatch);

        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await vm.AddFilesAsync([file]);
            Assert.Equal(StatusKind.Error, _status.Kind);
            Assert.False(vm.FileMatch.IsMatch);
            Assert.Single(_recent.Items);
            await vm.AddFilesAsync([file, Write("other.txt", "xyz")]);
            Assert.Equal(StatusKind.Warning, _status.Kind);
            Assert.Contains("Could not read 1", vm.FileNote);
            Assert.Equal("other.txt", vm.SelectedResult?.FileName);
        }

        await vm.AddFilesAsync([file]);
        Assert.True(vm.FileMatch.IsMatch);
        Assert.Empty(vm.FileNote);
        Assert.Equal(StatusKind.Success, _status.Kind);
        Assert.Equal(2, vm.ResultCount);
    }

    [Fact]
    public async Task DropWhileBusy_DoesNotReadTheDropOrChangeTheExpectedDigest()
    {
        var vm = new HashDeskViewModel(this, _status, _recent) { ExpectedHash = AbcSha256 };
        var other = Write("other.md5", AbcMd5);
        var enumerated = false;
        IEnumerable<string> SecondDrop()
        {
            enumerated = true;
            yield return other;
        }

        Task? second = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && vm.IsBusy)
                second = vm.AddFilesAsync(SecondDrop());
        };
        await vm.AddFilesAsync([Write("first.txt", "abc")]);

        Assert.True(second?.IsCompletedSuccessfully);
        Assert.Equal(AbcSha256, vm.ExpectedHash);
        Assert.False(enumerated);
        Assert.True(vm.FileMatch.IsMatch);
        Assert.Equal("first.txt", Assert.Single(vm.Results).FileName);
        Assert.Single(_recent.Items);
    }

    [Fact]
    public async Task CancelDuringDiscovery_AllowsRetryBeforeBlockedIteratorReturns()
    {
        var vm = new HashDeskViewModel(this, _status, _recent);
        var old = Write("old.md5", AbcMd5);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        IEnumerable<string> SlowDrop()
        {
            started.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            yield return old;
        }

        var pending = vm.AddFilesAsync(SlowDrop());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.True(vm.IsBusy);
            Assert.True(vm.IsDiscovering);
            Assert.True(vm.CancelCommand.CanExecute(null));
            Assert.False(vm.SelectFilesCommand.CanExecute(null));
            await vm.AddFilesAsync([old]);
            Assert.Contains("busy", _status.Message);
            Assert.Empty(vm.ExpectedHash);
            vm.CancelCommand.Execute(null);
            Assert.True(vm.SelectFilesCommand.CanExecute(null));
            Assert.False(vm.CancelCommand.CanExecute(null));
            Assert.False(vm.IsDiscovering);
            await vm.AddFilesAsync([Write("retry.sha1", AbcSha1)]);
        }
        finally
        {
            release.Set();
            await pending;
        }
        Assert.Equal(AbcSha1, vm.ExpectedHash);
        Assert.Contains("retry.sha1", _status.Message);
        Assert.Empty(_errors);
        Assert.Empty(_recent.Items);
    }

    // Simulates an OS read which may return bytes or fail even after cancellation.
    private sealed class PendingRead(string content, bool pauseAfterFirstByte = false) : MemoryStream(Encoding.UTF8.GetBytes(content))
    {
        public readonly TaskCompletionSource<CancellationToken> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (pauseAfterFirstByte && Position == 0)
                return await base.ReadAsync(buffer[..1], cancellationToken);
            Started.TrySetResult(cancellationToken);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return await base.ReadAsync(buffer, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task CancelInFlight_DiscardsLateReadsAndDoesNotReleaseRetry(bool checksum, bool failLate)
    {
        using var old = new PendingRead(checksum ? AbcMd5 : "abc");
        using var retry = new PendingRead(checksum ? AbcSha256 : "abc");
        var attempts = 0;
        var vm = new HashDeskViewModel(this, _status, _recent, new HashFileService(this,
            _ => ++attempts == 1 ? old : retry)) { ExpectedHash = AbcSha1 };
        var path = Write(checksum ? "sample.md5" : "sample.txt", "abc");
        var first = vm.AddFilesAsync([path]);
        var token = await old.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(checksum, vm.IsDiscovering);
        vm.CancelCommand.Execute(null);
        Assert.True(token.IsCancellationRequested);
        Assert.False(vm.IsBusy);
        Assert.Contains("cancelled", _status.Message);

        var second = vm.AddFilesAsync([path]);
        await retry.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (failLate) old.Release.SetException(new IOException("Disconnected"));
        else old.Release.SetResult();
        await first;

        Assert.True(vm.IsBusy);
        Assert.True(vm.CancelCommand.CanExecute(null));
        Assert.Empty(vm.Results);
        Assert.Empty(_recent.Items);
        Assert.Empty(_errors);
        Assert.Equal(AbcSha1, vm.ExpectedHash);
        retry.Release.SetResult();
        await second;
        Assert.False(vm.IsBusy);
        Assert.Empty(vm.CurrentFileLabel);
        Assert.Equal(0, vm.Progress);
        Assert.Equal(checksum ? 0 : 1, vm.ResultCount);
        Assert.Equal(checksum ? AbcSha256 : AbcSha1, vm.ExpectedHash);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelOrShutdownDuringSecondFile_KeepsOnlyCompletedResults(bool shutdown)
    {
        using var blocked = new PendingRead("second");
        var opened = new List<string>();
        var first = Write("first.txt", "abc");
        var second = Write("second.txt", "second");
        var vm = new HashDeskViewModel(this, _status, _recent, new HashFileService(this, path =>
        {
            opened.Add(path);
            return path == second ? blocked : File.OpenRead(path);
        }));
        var task = vm.AddFilesAsync([first, second, Write("third.txt", "third")]);
        var token = await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.ClearResultsCommand.CanExecute(null));
        if (shutdown) vm.CancelPending();
        else vm.CancelCommand.Execute(null);
        blocked.Release.SetResult();
        await task;

        Assert.True(token.IsCancellationRequested);
        Assert.Equal([first, second], opened);
        Assert.Equal(first, Assert.Single(vm.Results).FilePath);
        Assert.True(vm.ClearResultsCommand.CanExecute(null));
        Assert.Equal(0, vm.Progress);
        Assert.Empty(_recent.Items);
        if (!shutdown) Assert.Contains("cancelled after 1", _status.Message);
    }

    // Delay only the posted Progress<double> callbacks, allowing await continuations to run.
    private sealed class DelayedProgress : SynchronizationContext
    {
        public readonly ConcurrentQueue<Action> Reports = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (state is double) Reports.Enqueue(() => d(state));
            else base.Post(_ => Run(() => d(state)), null);
        }

        public void Run(Action action)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { action(); }
            finally { SetSynchronizationContext(previous); }
        }
    }

    [Fact]
    public async Task PostedProgress_IsIgnoredOnNextFileAndAfterCompletion()
    {
        using var blocked = new PendingRead("xyz", pauseAfterFirstByte: true);
        var first = Write("first.txt", "abc");
        var second = Write("second.txt", "xyz");
        var vm = new HashDeskViewModel(this, _status, _recent,
            new HashFileService(this, file => file == first ? File.OpenRead(file) : blocked));
        var context = new DelayedProgress();
        Task? batch = null;
        context.Run(() => batch = vm.AddFilesAsync([first, second]));
        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("2 of 2", vm.CurrentFileLabel);
        Assert.True(context.Reports.TryDequeue(out var previous));
        Assert.True(context.Reports.TryDequeue(out var current));
        current();
        Assert.InRange(vm.Progress, 33, 34);
        previous();
        Assert.InRange(vm.Progress, 33, 34);

        blocked.Release.SetResult();
        await batch!;
        Assert.True(context.Reports.TryDequeue(out var last));
        last();
        Assert.Equal(0, vm.Progress);
        Assert.Equal(2, vm.ResultCount);
    }
}
