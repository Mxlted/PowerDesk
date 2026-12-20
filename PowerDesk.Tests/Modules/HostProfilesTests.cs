using System.Text;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.HostProfiles.Models;
using PowerDesk.Modules.HostProfiles.Services;
using PowerDesk.Modules.HostProfiles.ViewModels;

namespace PowerDesk.Tests.Modules;

public sealed class HostProfilesTests
{
    [Fact]
    public void ParseLine_BlankAndComment()
    {
        Assert.Equal(HostsLineKind.Blank, HostProfilesLogic.ParseLine(1, "   ").Kind);
        var comment = HostProfilesLogic.ParseLine(2, "#  Copyright (c) Microsoft");
        Assert.Equal(HostsLineKind.Comment, comment.Kind);
        Assert.Equal("Copyright (c) Microsoft", comment.Comment);
    }

    [Fact]
    public void ParseLine_EntryWithAliasesAndInlineComment()
    {
        var line = HostProfilesLogic.ParseLine(3, "127.0.0.1\tlocalhost  dev.local # my box");
        Assert.Equal(HostsLineKind.Entry, line.Kind);
        Assert.Equal("127.0.0.1", line.Address);
        Assert.Equal(["localhost", "dev.local"], line.Hostnames);
        Assert.Equal("my box", line.Comment);
        Assert.Equal(3, line.LineNumber);
    }

    [Fact]
    public void ParseLine_Ipv6Entries()
    {
        Assert.Equal(HostsLineKind.Entry, HostProfilesLogic.ParseLine(1, "::1 localhost").Kind);
        Assert.Equal(HostsLineKind.Entry, HostProfilesLogic.ParseLine(1, "fe80::1%12 router").Kind);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("1.2.3 host")]
    [InlineData("256.1.1.1 host")]
    [InlineData("host 127.0.0.1")]
    [InlineData("127.0.0.1 *.example.com")]
    public void ParseLine_InvalidLines(string raw)
        => Assert.Equal(HostsLineKind.Invalid, HostProfilesLogic.ParseLine(1, raw).Kind);

    [Fact]
    public void Summarize_CountsAndLabel()
    {
        const string content = "# header\r\n\r\n127.0.0.1 localhost\n::1 localhost\r\nbad line\r\n";
        var s = HostProfilesLogic.Summarize(content);
        Assert.Equal(2, s.Entries);
        Assert.Equal(1, s.Comments);
        Assert.Equal(1, s.Invalid);
        Assert.Equal("2 active entries - 1 comment line - 1 invalid line", s.Label);
        Assert.Equal("Empty", HostProfilesLogic.Summarize("").Label);
        Assert.Equal("1 active entry", HostProfilesLogic.Summarize("10.0.0.1 a").Label);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("::1", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("256.1.1.1", false)]
    [InlineData("1.2.3", false)]
    [InlineData("1", false)]
    [InlineData("1.2.3.4.5", false)]
    [InlineData("abc", false)]
    [InlineData("1.2.3.x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidAddress_Strict(string? token, bool expected)
        => Assert.Equal(expected, HostProfilesLogic.IsValidAddress(token));

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("my-host.example.com", true)]
    [InlineData("under_score", true)]
    [InlineData("trailing.dot.", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("-bad", false)]
    [InlineData("bad-", false)]
    [InlineData("*.example.com", false)]
    [InlineData("a..b", false)]
    [InlineData("has space", false)]
    public void IsValidHostname_LabelRules(string? token, bool expected)
        => Assert.Equal(expected, HostProfilesLogic.IsValidHostname(token));

    [Fact]
    public void IsValidHostname_RejectsOverlongLabel()
        => Assert.False(HostProfilesLogic.IsValidHostname(new string('a', 64) + ".com"));

    [Theory]
    [InlineData("a\nb\nc", "a\r\nb\r\nc\r\n")]
    [InlineData("a\rb", "a\r\nb\r\n")]
    [InlineData("a\r\nb\r\n\r\n\r\n", "a\r\nb\r\n")]
    [InlineData("\uFEFF127.0.0.1 x", "127.0.0.1 x\r\n")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("\r\n\r\n   \r\n", "")]
    public void NormalizeForWrite_CrlfAndSingleTrailingNewline(string? input, string expected)
        => Assert.Equal(expected, HostProfilesLogic.NormalizeForWrite(input));

    [Fact]
    public void ContentEquals_IgnoresLineEndingDifferences()
    {
        Assert.True(HostProfilesLogic.ContentEquals("a\nb", "a\r\nb\r\n"));
        Assert.False(HostProfilesLogic.ContentEquals("a\nb", "a\nc"));
    }

    [Fact]
    public void Decode_HonorsBoms()
    {
        var utf8Bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("café")).ToArray();
        Assert.Equal("café", HostProfilesLogic.Decode(utf8Bom));

        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("wide")).ToArray();
        Assert.Equal("wide", HostProfilesLogic.Decode(utf16));

        var utf16Be = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("big")).ToArray();
        Assert.Equal("big", HostProfilesLogic.Decode(utf16Be));
    }

    [Fact]
    public void Decode_StrictUtf8ThenLatin1Fallback()
    {
        Assert.Equal("café", HostProfilesLogic.Decode(Encoding.UTF8.GetBytes("café")));
        Assert.Equal("café", HostProfilesLogic.Decode(Encoding.Latin1.GetBytes("café")));
        Assert.Equal(string.Empty, HostProfilesLogic.Decode([]));
        Assert.Equal(string.Empty, HostProfilesLogic.Decode(null));
    }

    [Fact]
    public void ValidateProfileName_Rules()
    {
        string[] existing = ["Work", "Home"];
        Assert.NotNull(HostProfilesLogic.ValidateProfileName("", existing));
        Assert.NotNull(HostProfilesLogic.ValidateProfileName("   ", existing));
        Assert.NotNull(HostProfilesLogic.ValidateProfileName(new string('x', 65), existing));
        Assert.Contains("already exists", HostProfilesLogic.ValidateProfileName(" work ", existing));
        Assert.Null(HostProfilesLogic.ValidateProfileName("Work", existing, currentName: "Work"));
        Assert.Null(HostProfilesLogic.ValidateProfileName("Lab", existing));
    }

    [Fact]
    public void MakeUniqueName_AppendsCounter()
    {
        string[] existing = ["Hosts", "hosts (2)"];
        Assert.Equal("Hosts (3)", HostProfilesLogic.MakeUniqueName("Hosts", existing));
        Assert.Equal("Fresh", HostProfilesLogic.MakeUniqueName("  Fresh ", existing));
        Assert.Equal("Hosts profile", HostProfilesLogic.MakeUniqueName("   ", existing));
    }

    [Fact]
    public void BackupFileName_IsTimestamped()
        => Assert.Equal("hosts-backup-20260825-143005.txt", HostProfilesLogic.BackupFileName(new DateTime(2026, 8, 25, 14, 30, 5)));

    [Fact]
    public void Preview_ReportsDuplicateRemovalsAndNewMappingsInFileOrder()
    {
        var source = new HostsSnapshot(Encoding.UTF8.GetBytes("# keep\n::1 test\n::1 test\n# old\n"));
        var preview = HostProfilesLogic.Preview(source, "# keep\n::1 test\n10.0.0.1 test\n\n");
        Assert.True(preview.HasChanges);
        Assert.Equal("1 line added, 2 lines removed.", preview.Summary);
        Assert.Equal("- ::1 test\r\n- # old\r\n+ 10.0.0.1 test", preview.Details);
    }

    [Theory]
    [InlineData(null, "# new", "Create a new hosts file.")]
    [InlineData("# old", " \n", "Clear the entire hosts file.")]
    [InlineData("# old\n", "# old", "Only the file format will change.")]
    [InlineData("a\nb", "b\na", "The same lines will be written in a different order.")]
    [InlineData("# old\r\n", "# old\n\n", "No changes to apply.")]
    public void Preview_ExplainsWholeFileChanges(string? original, string proposed, string expected)
    {
        var source = new HostsSnapshot(original is null ? null : Encoding.UTF8.GetBytes(original));
        var preview = HostProfilesLogic.Preview(source, proposed);
        Assert.Equal(expected, preview.Summary);
        Assert.Equal(expected != "No changes to apply.", preview.HasChanges);
    }

    [Fact]
    public void DefaultHostsPath_PointsAtDriversEtc()
        => Assert.EndsWith(Path.Combine("drivers", "etc", "hosts"), HostProfilesLogic.DefaultHostsPath, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void SplitLines_MixedEndings()
        => Assert.Equal(["a", "b", "c", ""], HostProfilesLogic.SplitLines("a\r\nb\nc\r"));

    // ---------- import / export naming ----------

    [Theory]
    [InlineData(@"C:\Windows\System32\drivers\etc\hosts", "Imported hosts")]
    [InlineData(@"C:\x\HOSTS", "Imported hosts")]
    [InlineData(@"C:\x\work.hosts", "work")]
    [InlineData(@"C:\x\dev machines.txt", "dev machines")]
    [InlineData(@"C:\x\hosts.bak", "Imported hosts")]
    [InlineData(@"C:\x\blocklist.conf", "blocklist")]
    [InlineData(@"C:\x\site.example.com", "site.example.com")]
    [InlineData("", "Imported hosts")]
    [InlineData(null, "Imported hosts")]
    public void ProfileNameFromPath_StripsGenericExtensionsAndFallsBack(string? path, string expected)
        => Assert.Equal(expected, HostProfilesLogic.ProfileNameFromPath(path));

    [Fact]
    public void ProfileNameFromPath_TrimsToLimit()
    {
        var name = HostProfilesLogic.ProfileNameFromPath(@"C:\x\" + new string('a', 200) + ".txt");
        Assert.Equal(HostProfilesLogic.MaxProfileNameLength, name.Length);
    }

    [Theory]
    [InlineData("Work", "Work.txt")]
    [InlineData("  Home / Lab: v2  ", "Home - Lab- v2.txt")]
    [InlineData("", "hosts.txt")]
    [InlineData(null, "hosts.txt")]
    [InlineData("...", "hosts.txt")]
    public void ExportFileName_IsSafeForTheFileSystem(string? name, string expected)
    {
        var result = HostProfilesLogic.ExportFileName(name);
        Assert.Equal(expected, result);
        Assert.DoesNotContain(result, c => Path.GetInvalidFileNameChars().Contains(c));
    }
}

public sealed class HostProfilesFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("PowerDeskHosts-").FullName;
    private string Hosts => Path.Combine(_dir, "hosts");
    private string Backups => Path.Combine(_dir, "backups");
    private string Settings => Path.Combine(Backups, "settings.json");
    private readonly StatusService _status = new();
    private readonly RecentActionsService _recent = new();
    private readonly FakeConfirm _confirm = new();
    private int _flushes;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_dir, recursive: true);
    }

    private sealed class NullLogger : ILogger
    {
        public string LogFilePath => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }

    private sealed class FakeConfirm : IConfirmationService
    {
        public string? Message { get; private set; }
        public bool Destructive { get; private set; }
        public Func<bool> Answer { get; set; } = () => true;
        public bool Confirm(string message, string title, bool destructive = false)
        {
            Message = message;
            Destructive = destructive;
            return Answer();
        }
    }

    private async Task<HostProfilesViewModel> CreateAsync(bool admin = true, Func<bool>? flush = null)
    {
        var log = new NullLogger();
        var vm = new HostProfilesViewModel(log, new JsonStorageService(log), _status, _recent,
            new PermissionService(), _confirm, new HostsFileService(Hosts), Backups, admin, () =>
            {
                _flushes++;
                return flush?.Invoke() ?? true;
            });
        await vm.InitializeAsync();
        return vm;
    }

    private static HostProfile SelectDraft(HostProfilesViewModel vm, string content = "::1 new")
    {
        var draft = new HostProfile { Name = "Work", Content = content };
        vm.Profiles.Add(draft);
        vm.SelectedProfile = draft;
        return draft;
    }

    [Fact]
    public void HostsFileService_WriteWithBackup_RoundTrip()
    {
        var original = Encoding.Latin1.GetBytes("# original\r\n127.0.0.1 café\r\n");
        File.WriteAllBytes(Hosts, original);
        File.SetAttributes(Hosts, File.GetAttributes(Hosts) | FileAttributes.ReadOnly);
        var service = new HostsFileService(Hosts);
        var source = service.Read();
        Assert.Equal("# original\r\n127.0.0.1 café\r\n", source.Content);

        var stamp = new DateTime(2026, 1, 2, 3, 4, 5);
        var result = service.WriteWithBackup(source, "# new\n10.0.0.1 a\n\n", Backups, stamp);

        Assert.Equal(Path.Combine(Backups, "hosts-backup-20260102-030405.txt"), result.BackupPath);
        Assert.Equal(original, File.ReadAllBytes(result.BackupPath!));
        Assert.True(result.ReadOnlyRestored);
        Assert.Equal(Encoding.ASCII.GetBytes("# new\r\n10.0.0.1 a\r\n"), File.ReadAllBytes(Hosts));
        Assert.True(File.GetAttributes(Hosts).HasFlag(FileAttributes.ReadOnly));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal("# new\r\n10.0.0.1 a\r\n", service.Read().Content);
    }

    [Fact]
    public void HostsFileService_MissingFile_ReadsEmptyAndNoBackup()
    {
        var service = new HostsFileService(Hosts);
        var source = service.Read();
        Assert.Null(source.Bytes);
        Assert.Equal(string.Empty, source.Content);

        var result = service.WriteWithBackup(source, "1.1.1.1 one", Backups, DateTime.Now);
        Assert.Null(result.BackupPath);
        Assert.Equal("1.1.1.1 one\r\n", File.ReadAllText(Hosts));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void SameSecond_PreservesEachOriginalAndUnrelatedStagingFile()
    {
        var service = new HostsFileService(Hosts);
        var timestamp = new DateTime(2026, 1, 2, 3, 4, 5);
        var original = Encoding.Latin1.GetBytes("# café\n");
        File.WriteAllBytes(Hosts, original);
        File.WriteAllText(Hosts + ".powerdesk.tmp", "unrelated");

        var first = service.WriteWithBackup(service.Read(), "# first", Backups, timestamp).BackupPath;
        var second = service.WriteWithBackup(service.Read(), "# second", Backups, timestamp).BackupPath;

        Assert.NotEqual(first, second);
        Assert.Equal("hosts-backup-20260102-030405-2.txt", Path.GetFileName(second));
        Assert.Equal(original, File.ReadAllBytes(first!));
        Assert.Equal("# first\r\n", File.ReadAllText(second!));
        Assert.Equal("# second\r\n", File.ReadAllText(Hosts));
        Assert.Equal("unrelated", File.ReadAllText(Hosts + ".powerdesk.tmp"));
        Assert.Single(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", null)]
    [InlineData("# original\r\n", "# original\n")]
    [InlineData("# original\r\n", "\uFEFF# original\r\n")]
    public void StaleSource_DistinguishesMissingEmptyAndByteOnlyEdits(string? before, string? after)
    {
        var service = new HostsFileService(Hosts);
        if (before is not null) File.WriteAllText(Hosts, before);
        var source = service.Read();
        if (after is null) File.Delete(Hosts);
        else File.WriteAllText(Hosts, after);

        Assert.Throws<HostsChangedException>(() => service.WriteWithBackup(source, "# new", Backups, DateTime.Now));
        Assert.Equal(after is null ? null : Encoding.UTF8.GetBytes(after), service.Read().Bytes);
        Assert.False(Directory.Exists(Backups));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void FailedReplacement_RestoresReadOnlyAndLeavesRecoverableOriginal()
    {
        var service = new HostsFileService(Hosts);
        File.WriteAllText(Hosts, "# café\n", Encoding.Unicode);
        File.SetAttributes(Hosts, FileAttributes.ReadOnly);
        var source = service.Read();
        using var denyDelete = File.Open(Hosts, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        Assert.ThrowsAny<IOException>(() => service.WriteWithBackup(source, "# new", Backups, DateTime.Now));

        Assert.Equal(source.Bytes, File.ReadAllBytes(Hosts));
        Assert.Equal(source.Bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Backups))));
        Assert.True(File.GetAttributes(Hosts).HasFlag(FileAttributes.ReadOnly));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public async Task Apply_CancelShowsWhatWillBeClearedAndMakesNoChanges()
    {
        File.WriteAllText(Hosts, "127.0.0.1 old");
        var vm = await CreateAsync();
        var draft = SelectDraft(vm, " \r\n");
        _confirm.Answer = () => false;

        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);

        Assert.True(_confirm.Destructive);
        Assert.Contains("Clear the entire hosts file", _confirm.Message);
        Assert.Contains("1 active entry", _confirm.Message);
        Assert.Contains("Empty", _confirm.Message);
        Assert.Equal("127.0.0.1 old", File.ReadAllText(Hosts));
        Assert.Same(draft, vm.SelectedProfile);
        Assert.False(Directory.Exists(Backups));
        Assert.Empty(_recent.Items);
        Assert.Equal(0, _flushes);
        Assert.False(vm.IsApplying);
    }

    [Fact]
    public async Task Apply_NonAdminCanPreviewButCannotWrite()
    {
        var vm = await CreateAsync(admin: false);
        SelectDraft(vm);
        Assert.Contains("Create a new hosts file", vm.ChangeSummary);
        Assert.False(vm.ApplySelectedProfileCommand.CanExecute(null));
        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);
        Assert.Null(_confirm.Message);
        Assert.False(File.Exists(Hosts));
        Assert.Equal(0, _flushes);
    }

    [Fact]
    public async Task Apply_ChangedDuringConfirmationBlocksRetryUntilReloadAndPreservesEdits()
    {
        File.WriteAllText(Hosts, "127.0.0.1 old");
        var vm = await CreateAsync();
        var draft = SelectDraft(vm);
        _confirm.Answer = () =>
        {
            File.WriteAllText(Hosts, "::1 external");
            return true;
        };

        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);

        Assert.Equal("::1 external", File.ReadAllText(Hosts));
        Assert.False(Directory.Exists(Backups));
        Assert.Empty(_recent.Items);
        Assert.Equal(0, _flushes);
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Contains("Reload hosts", vm.ReloadNotice);
        Assert.False(vm.ApplySelectedProfileCommand.CanExecute(null));
        Assert.False(vm.SaveCurrentAsProfileCommand.CanExecute(null));
        Assert.True(vm.LoadCurrentHostsCommand.CanExecute(null));

        vm.LoadCurrentHostsCommand.Execute(null);
        Assert.Null(vm.ReloadNotice);
        Assert.Same(draft, vm.SelectedProfile);
        Assert.Equal("- ::1 external\r\n+ ::1 new", vm.ChangeDetails);
        Assert.True(vm.ApplySelectedProfileCommand.CanExecute(null));
        _confirm.Answer = () => true;
        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);
        Assert.Equal("::1 new\r\n", File.ReadAllText(Hosts));
        Assert.Equal("::1 external", File.ReadAllText(Assert.Single(Directory.GetFiles(Backups, "hosts-backup-*"))));
        Assert.Equal(1, _flushes);
        Assert.Equal(StatusKind.Success, _status.Kind);
        Assert.Equal("No changes to apply.", vm.ChangeSummary);
        Assert.False(vm.ApplySelectedProfileCommand.CanExecute(null));
        draft.Content = "::1 updated";
        Assert.True(vm.ApplySelectedProfileCommand.CanExecute(null));
        Assert.Contains("- ::1 new", vm.ChangeDetails);
    }

    [Fact]
    public async Task Reload_LockedFileInvalidatesBaselineWithoutDiscardingProfile()
    {
        File.WriteAllText(Hosts, "# original");
        var vm = await CreateAsync();
        var draft = SelectDraft(vm);
        using (File.Open(Hosts, FileMode.Open, FileAccess.Read, FileShare.None))
            vm.LoadCurrentHostsCommand.Execute(null);

        Assert.Null(vm.LastLoaded);
        Assert.Contains("Reload hosts", vm.ReloadNotice);
        Assert.False(vm.ApplySelectedProfileCommand.CanExecute(null));
        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);
        Assert.Null(_confirm.Message);
        Assert.Equal(0, _flushes);
        Assert.False(vm.SaveCurrentAsProfileCommand.CanExecute(null));
        vm.LoadCurrentHostsCommand.Execute(null);
        Assert.Same(draft, vm.SelectedProfile);
        Assert.True(vm.ApplySelectedProfileCommand.CanExecute(null));
        Assert.True(vm.SaveCurrentAsProfileCommand.CanExecute(null));
    }

    [Fact]
    public async Task Apply_CannotReadSourceWhenWritingPreservesFileAndSkipsCacheFlush()
    {
        File.WriteAllText(Hosts, "# before");
        var vm = await CreateAsync();
        var draft = SelectDraft(vm);
        using (File.Open(Hosts, FileMode.Open, FileAccess.Read, FileShare.None))
            await vm.ApplySelectedProfileCommand.ExecuteAsync(null);

        Assert.Equal(StatusKind.Error, _status.Kind);
        Assert.Equal("# before", File.ReadAllText(Hosts));
        Assert.Same(draft, vm.SelectedProfile);
        Assert.False(Directory.Exists(Backups));
        Assert.Empty(_recent.Items);
        Assert.Equal(0, _flushes);
    }

    [Fact]
    public async Task Apply_BackupFailureKeepsFileReadOnlyAndCanRetry()
    {
        File.WriteAllText(Hosts, "# original");
        File.SetAttributes(Hosts, FileAttributes.ReadOnly);
        var vm = await CreateAsync();
        var draft = SelectDraft(vm);
        File.WriteAllText(Backups, "occupied");

        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);

        Assert.Equal(StatusKind.Error, _status.Kind);
        Assert.Contains("Backup failed", _status.Message);
        Assert.Equal("# original", File.ReadAllText(Hosts));
        Assert.True(File.GetAttributes(Hosts).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal("occupied", File.ReadAllText(Backups));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Same(draft, vm.SelectedProfile);
        Assert.Empty(_recent.Items);
        Assert.Equal(0, _flushes);
        File.Delete(Backups);
        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);
        Assert.Equal(StatusKind.Success, _status.Kind);
        Assert.Equal("::1 new\r\n", File.ReadAllText(Hosts));
        Assert.True(File.GetAttributes(Hosts).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(1, _flushes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Apply_MissingFileReportsCacheOutcomeSeparatelyFromWrite(bool flushed, bool throws)
    {
        var vm = await CreateAsync(flush: () => throws ? throw new IOException("cache unavailable") : flushed);
        SelectDraft(vm, "# test\nbad line");

        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);

        Assert.Contains("no previous file", _confirm.Message);
        Assert.Contains("invalid", _confirm.Message);
        Assert.Equal(1, _flushes);
        Assert.Equal("# test\r\nbad line\r\n", vm.CurrentHosts);
        Assert.Equal(vm.CurrentHosts, File.ReadAllText(Hosts));
        Assert.Empty(Directory.GetFiles(Backups, "hosts-backup-*"));
        Assert.Single(_recent.Items);
        Assert.Equal(flushed ? StatusKind.Success : StatusKind.Warning, _status.Kind);
        Assert.Contains("applied", _status.Message);
        Assert.Contains(flushed ? "cache flushed" : "cache could not be flushed", _status.Message);
        Assert.False(vm.IsApplying);
        Assert.False(vm.ApplySelectedProfileCommand.CanExecute(null));
    }

    [Fact]
    public async Task Apply_ReadbackFailureReportsCommittedWriteAndPausesFurtherChanges()
    {
        FileStream? locked = null;
        var vm = await CreateAsync(flush: () =>
        {
            locked = File.Open(Hosts, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        });
        SelectDraft(vm);
        try { await vm.ApplySelectedProfileCommand.ExecuteAsync(null); }
        finally { locked?.Dispose(); }

        Assert.Equal("::1 new\r\n", File.ReadAllText(Hosts));
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Contains("applied", _status.Message);
        Assert.Contains("Reload hosts", vm.ReloadNotice);
        Assert.False(vm.ApplySelectedProfileCommand.CanExecute(null));
        Assert.Single(_recent.Items);
        vm.LoadCurrentHostsCommand.Execute(null);
        Assert.Null(vm.ReloadNotice);
        Assert.Equal("No changes to apply.", vm.ChangeSummary);
    }

    [Fact]
    public async Task Apply_ExternalEditAfterWriteRequiresReloadInsteadOfReportingSuccess()
    {
        File.WriteAllText(Hosts, "# before");
        var vm = await CreateAsync(flush: () =>
        {
            File.WriteAllText(Hosts, "# after");
            return true;
        });
        SelectDraft(vm);
        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);

        Assert.Equal(1, _flushes);
        Assert.Equal("# after", File.ReadAllText(Hosts));
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Contains("changed again", vm.ReloadNotice);
        Assert.False(vm.ApplySelectedProfileCommand.CanExecute(null));
        Assert.Contains("hosts-backup-", _status.Message);
        Assert.Equal("# before", File.ReadAllText(Assert.Single(Directory.GetFiles(Backups, "hosts-backup-*"))));
    }

    [Fact]
    public async Task Apply_SettingsFailureKeepsTheWriteOutcomeAndOriginalSettings()
    {
        Directory.CreateDirectory(Backups);
        File.WriteAllText(Settings, "damaged");
        File.WriteAllText(Hosts, "# before");
        var vm = await CreateAsync(flush: () => false);
        var draft = SelectDraft(vm);
        await vm.SaveSelectedProfileCommand.ExecuteAsync(null);
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Contains("memory only", _status.Message);
        Assert.Same(draft, vm.SelectedProfile);

        await vm.ApplySelectedProfileCommand.ExecuteAsync(null);

        Assert.Equal("::1 new\r\n", File.ReadAllText(Hosts));
        Assert.Equal("damaged", File.ReadAllText(Settings));
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Contains("applied", _status.Message);
        Assert.Contains("cache could not be flushed", _status.Message);
        Assert.Contains("memory only", _status.Message);
        Assert.Contains("hosts-backup-", _status.Message);
        Assert.Single(_recent.Items);
    }

    [Fact]
    public async Task ImportExport_DecodesLegacyFilePersistsUniqueNamesAndWritesNormalizedUtf8()
    {
        var vm = await CreateAsync(admin: false);
        var name = new string('a', HostProfilesLogic.MaxProfileNameLength);
        var input = Path.Combine(_dir, name + ".hosts");
        File.WriteAllBytes(input, Encoding.Latin1.GetBytes("# café\n::1 test\n\n"));
        await vm.ImportProfilesFromPathsAsync([input, input, _dir, Hosts]);
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Equal(name, Assert.Single(vm.Profiles).Name);
        Assert.Contains("Skipped", _status.Message);
        await vm.ImportProfilesFromPathsAsync([input]);
        Assert.Equal(StatusKind.Success, _status.Kind);
        var profile = vm.SelectedProfile!;
        Assert.Equal(name[..^4] + " (2)", profile.Name);
        Assert.Equal("# café\n::1 test\n\n", profile.Content);

        var saved = await CreateAsync(admin: false);
        Assert.Equal(2, saved.Profiles.Count);
        Assert.Equal(profile.Content, saved.SelectedProfile!.Content);
        var output = Path.Combine(_dir, "export.txt");
        saved.ExportProfile(saved.SelectedProfile, output);
        Assert.Equal(StatusKind.Success, _status.Kind);
        Assert.Equal(Encoding.UTF8.GetBytes("# café\r\n::1 test\r\n"), File.ReadAllBytes(output));
        Assert.False(File.Exists(Hosts));
        Assert.Equal(0, _flushes);
    }

    [Fact]
    public async Task Import_FailedSaveKeepsTheNamedDraftAndAllowsRetry()
    {
        var vm = await CreateAsync();
        var input = Path.Combine(_dir, "dev.txt");
        File.WriteAllText(input, "::1 dev");
        vm.NewProfileName = " Local ";
        File.WriteAllText(Backups, "occupied");
        await vm.ImportProfilesFromPathsAsync([input]);
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Contains("memory only", _status.Message);
        Assert.Empty(_recent.Items);
        Assert.Equal("Local", Assert.Single(vm.Profiles).Name);
        File.Delete(Backups);
        await vm.SaveSelectedProfileCommand.ExecuteAsync(null);
        Assert.Equal(StatusKind.Success, _status.Kind);
        Assert.Equal("::1 dev", Assert.Single((await CreateAsync()).Profiles).Content);
    }

    [Fact]
    public async Task Export_RefusesHostsDestinationAndReportsFailedWrite()
    {
        File.WriteAllText(Hosts, "# before");
        var vm = await CreateAsync();
        var draft = SelectDraft(vm);
        vm.ExportProfile(draft, Path.Combine(_dir, ".", "HOSTS"));
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Assert.Equal("# before", File.ReadAllText(Hosts));
        var output = Path.Combine(_dir, "export.txt");
        File.WriteAllText(output, "previous export");
        using (File.Open(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            vm.ExportProfile(draft, output);
        Assert.Equal(StatusKind.Error, _status.Kind);
        Assert.Equal("previous export", File.ReadAllText(output));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Empty(_recent.Items);
        Assert.Equal(0, _flushes);

        vm.ExportProfile(draft, output);
        Assert.Equal(StatusKind.Success, _status.Kind);
        Assert.Equal("::1 new\r\n", File.ReadAllText(output));
    }
}
