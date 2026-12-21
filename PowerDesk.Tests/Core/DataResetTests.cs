using PowerDesk.Core.Logging;
using PowerDesk.Core.Models;
using PowerDesk.Core.Storage;

namespace PowerDesk.Tests.Core;

public sealed class DataResetTests : IDisposable, ILogger
{
    private readonly string _root = Directory.CreateTempSubdirectory("PowerDeskReset-").FullName;
    private readonly JsonStorageService _storage;
    private readonly string _settings;
    private readonly string _backup;
    private bool _registered = true;
    private int _removals;

    public DataResetTests()
    {
        _storage = new(this);
        _settings = Path.Combine(_root, "settings.json");
        var folder = Directory.CreateDirectory(Path.Combine(_root, "Modules", "HostProfiles"));
        _backup = Path.Combine(folder.FullName, "hosts-backup-1");
        File.WriteAllText(_settings, "preferences");
        File.WriteAllText(_backup, "original");
    }

    private ResetResult Reset() => _storage.Reset(_root, () => { _removals++; _registered = false; }, () => _registered);

    [Fact]
    public async Task LockedFile_StopsBeforeChangingAnythingAndAllowsRetry()
    {
        using (File.Open(_backup, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var blocked = Reset();
            Assert.Equal(ResetState.Blocked, blocked.State);
            Assert.False(blocked.MustExit);
            Assert.Contains("hosts-backup-1", blocked.Message);
            Assert.Equal("preferences", File.ReadAllText(_settings));
            Assert.True(_registered);
            Assert.Equal(0, _removals);
        }
        Assert.Equal("original", File.ReadAllText(_backup));
        Assert.True(await _storage.SaveAsync(_settings, new AppSettings()));
        Assert.Equal(ResetState.Complete, Reset().State);
        Assert.Equal(1, _removals);
    }

    [Fact]
    public void ReadOnlyFile_BlocksBeforeClearingStartup()
    {
        File.SetAttributes(_settings, FileAttributes.ReadOnly);
        try
        {
            Assert.Equal(ResetState.Blocked, Reset().State);
            Assert.Equal(0, _removals);
            Assert.Equal("original", File.ReadAllText(_backup));
        }
        finally { File.SetAttributes(_settings, FileAttributes.Normal); }
    }

    [Theory]
    [InlineData("write")]
    [InlineData("readback")]
    [InlineData("still registered")]
    public async Task RegistrationFailure_PreservesFilesAndNormalSaves(string failure)
    {
        var outcome = _storage.Reset(_root,
            () => { if (failure == "write") throw new UnauthorizedAccessException(); },
            () => failure == "readback" ? throw new IOException() : _registered);
        Assert.Equal(ResetState.Blocked, outcome.State);
        Assert.Contains("Windows startup", outcome.Message);
        Assert.Equal("preferences", File.ReadAllText(_settings));
        Assert.Equal("original", File.ReadAllText(_backup));
        Assert.True(await _storage.SaveAsync(_settings, new AppSettings()));
    }

    [Fact]
    public async Task SuccessfulReset_RemovesRecoveryCopiesAndRejectsQueuedAndLateWrites()
    {
        File.WriteAllText(_settings + ".tmp", "staged");
        File.WriteAllText(_settings + ".bak", "backup");
        File.WriteAllText(_settings + ".unreadable-test", "damaged");
        var settings = new AppSettings { Theme = AppTheme.Light, LastPage = "HashDesk" };
        Task<bool>? queued = null;
        ResetResult? second = null;
        var result = _storage.Reset(_root, () =>
        {
            queued = _storage.SaveAsync(_settings, settings);
            second = Reset();
            _registered = false;
        }, () => _registered);
        Assert.Equal(ResetState.Blocked, second!.State);
        Assert.Equal(ResetState.Complete, result.State);
        Assert.True(result.MustExit);
        Assert.False(_registered);
        Assert.False(await queued!);
        Assert.False(await _storage.SaveAsync(_backup, settings));
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
        Assert.Equal(AppTheme.Light, settings.Theme);
        Assert.Equal("HashDesk", settings.LastPage);
    }

    [Fact]
    public async Task SharingChangeAfterPreflight_ReportsPartialResetAndPreventsResurrection()
    {
        var last = Directory.EnumerateFileSystemEntries(_root).Last();
        var locked = Directory.Exists(last) ? _backup : _settings;
        FileStream? stream = null;
        ResetResult result;
        try
        {
            result = _storage.Reset(_root, () =>
            {
                stream = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);
                _registered = false;
            }, () => _registered);
        }
        finally { stream?.Dispose(); }

        Assert.Equal(ResetState.Incomplete, result.State);
        Assert.Contains("1 of 2", result.Message);
        Assert.True(result.MustExit);
        Assert.False(await _storage.SaveAsync(_settings, new AppSettings()));
        Assert.Equal(locked, Assert.Single(Directory.GetFiles(_root, "*", SearchOption.AllDirectories)));
    }

    [Fact]
    public void NewFileDuringReset_IsPreservedAndReported()
    {
        var path = Path.Combine(_root, "concurrent.json");
        var outcome = _storage.Reset(_root, () => File.WriteAllText(path, "new"), () => false);
        Assert.Equal(ResetState.Incomplete, outcome.State);
        Assert.Contains("concurrent.json", outcome.Message);
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public void ReplacementAfterPreflight_IsNotDeleted()
    {
        var outcome = _storage.Reset(_root, () => File.WriteAllText(_settings, "new preferences"), () => false);
        Assert.NotEqual(ResetState.Complete, outcome.State);
        Assert.Contains("settings.json", outcome.Message);
        Assert.Equal("new preferences", File.ReadAllText(_settings));
    }

    [Fact]
    public void RegistrationReappearsAfterDeletion_RequiresExitWithoutSuccess()
    {
        var checks = 0;
        var outcome = _storage.Reset(_root, () => { }, () => ++checks == 2);
        Assert.Equal(ResetState.Incomplete, outcome.State);
        Assert.Contains("reappeared", outcome.Message);
        Assert.True(outcome.MustExit);
    }

    [Fact]
    public void FileInsteadOfRoot_IsNeverDeleted()
    {
        var outcome = _storage.Reset(_settings, () => _removals++, () => false);
        Assert.Equal(ResetState.Blocked, outcome.State);
        Assert.Equal(0, _removals);
        Assert.True(File.Exists(_settings));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
    string ILogger.LogFilePath => string.Empty;
    void ILogger.Info(string message) { }
    void ILogger.Warn(string message) { }
    void ILogger.Error(string message, Exception? ex) { }
}
