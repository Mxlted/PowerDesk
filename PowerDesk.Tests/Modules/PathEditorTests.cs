using PowerDesk.Core.Logging;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.PathEditor.Models;
using PowerDesk.Modules.PathEditor.Services;
using PowerDesk.Modules.PathEditor.ViewModels;

namespace PowerDesk.Tests.Modules;

public sealed class PathEditorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "PowerDeskTests", Guid.NewGuid().ToString("N"));
    private readonly StatusService _status = new();

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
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
        public bool Answer { get; set; } = true;
        public int Calls { get; private set; }
        public bool Destructive { get; private set; }
        public bool Confirm(string message, string title, string action, bool destructive = false)
        {
            Calls++;
            Destructive = destructive;
            return Answer;
        }
    }

    private sealed class FakePathStore : IPathStore
    {
        public Dictionary<PathScope, string> Values { get; } = new()
        {
            [PathScope.User] = @"%USERPROFILE%\bin;C:\Tools;",
            [PathScope.Machine] = @"%SystemRoot%\system32;%SystemRoot%;C:\Program Files\Git\cmd",
        };
        public List<(PathScope Scope, string Value)> Writes { get; } = new();
        public bool FailRead { get; set; }
        public Action? BeforeWrite { get; set; }

        public string Read(PathScope scope)
        {
            if (FailRead) throw new IOException("Unavailable");
            return Values[scope];
        }

        public bool TryWrite(PathScope scope, string expected, string value)
        {
            BeforeWrite?.Invoke();
            if (Read(scope) != expected) return false;
            Writes.Add((scope, value));
            Values[scope] = value;
            return true;
        }
    }

    private (PathEditorViewModel Vm, FakePathStore Store, FakeConfirm Confirm, string SettingsFile) CreateViewModel()
    {
        var file = Path.Combine(_dir, "settings.json");
        var store = new FakePathStore();
        var confirm = new FakeConfirm();
        var vm = new PathEditorViewModel(
            new NullLogger(),
            new JsonStorageService(new NullLogger()),
            _status,
            new RecentActionsService(),
            new PermissionService(),
            confirm,
            store,
            file);
        return (vm, store, confirm, file);
    }

    // ---------- PathLogic ----------

    [Fact]
    public void Split_TrimsAndDropsEmptyEntries()
    {
        var entries = PathLogic.Split(@" C:\A ;;C:\B; ;C:\C\ ");
        Assert.Equal(new[] { @"C:\A", @"C:\B", @"C:\C\" }, entries);
        Assert.Empty(PathLogic.Split(null));
        Assert.Empty(PathLogic.Split(";;"));
    }

    [Fact]
    public void Split_HonoursQuotedEntriesContainingSemicolons()
    {
        var entries = PathLogic.Split(@"C:\First;""C:\Odd;Name"";C:\Last");
        Assert.Equal(new[] { @"C:\First", @"""C:\Odd;Name""", @"C:\Last" }, entries);
    }

    [Fact]
    public void Join_QuotesEntriesWithSemicolonsAndSkipsBlanks()
    {
        var joined = PathLogic.Join(new[] { @"C:\A", "", " ", @"C:\Odd;Name", @"""C:\Already;Quoted""", null });
        Assert.Equal(@"C:\A;""C:\Odd;Name"";""C:\Already;Quoted""", joined);
    }

    [Fact]
    public void SplitThenJoin_RoundTripsExpandableEntries()
    {
        const string raw = @"%SystemRoot%\system32;%SystemRoot%;""C:\Odd;Name"";C:\Tools";
        Assert.Equal(raw, PathLogic.Join(PathLogic.Split(raw)));
    }

    [Theory]
    [InlineData(@"C:\Tools", @"c:\tools\")]
    [InlineData(@"C:\Tools", @"C:/Tools/")]
    [InlineData(@"C:\Tools", @"""C:\Tools""")]
    [InlineData(@"C:\Tools", @"  C:\Tools  ")]
    [InlineData(@"C:\Tools\Sub", @"C:\Tools\.\Sub\")]
    public void NormalizeForCompare_TreatsVariantsAsEqual(string a, string b)
    {
        Assert.Equal(PathLogic.NormalizeForCompare(a), PathLogic.NormalizeForCompare(b), ignoreCase: true);
    }

    [Fact]
    public void NormalizeForCompare_ExpandsEnvironmentVariables()
    {
        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        Assert.False(string.IsNullOrEmpty(systemRoot));
        Assert.Equal(
            PathLogic.NormalizeForCompare(Path.Combine(systemRoot!, "system32")),
            PathLogic.NormalizeForCompare(@"%SystemRoot%\system32\"),
            ignoreCase: true);
    }

    [Fact]
    public void NormalizeForCompare_KeepsDriveRootsAndBlankStaysBlank()
    {
        Assert.Equal(@"C:\", PathLogic.NormalizeForCompare(@"C:\"));
        Assert.Equal(@"C:\", PathLogic.NormalizeForCompare("C:"));
        Assert.Equal(string.Empty, PathLogic.NormalizeForCompare("   "));
        Assert.Equal(string.Empty, PathLogic.NormalizeForCompare("\"\""));
    }

    [Fact]
    public void TrimTrailingSeparators_HandlesRootsAndNestedPaths()
    {
        Assert.Equal(@"C:\Tools", PathLogic.TrimTrailingSeparators(@"C:\Tools\\"));
        Assert.Equal(@"C:\", PathLogic.TrimTrailingSeparators(@"C:\"));
        Assert.Equal(@"C:\", PathLogic.TrimTrailingSeparators("C:"));
        Assert.Equal(@"\", PathLogic.TrimTrailingSeparators(@"\"));
        Assert.Equal(string.Empty, PathLogic.TrimTrailingSeparators(string.Empty));
    }

    [Fact]
    public void FlagDuplicates_FlagsLaterOccurrencesOnlyCaseInsensitively()
    {
        var flags = PathLogic.FlagDuplicates(new[] { @"C:\Tools", @"C:\Other", @"c:\tools\", "", @"""C:\Tools""", @"C:\OTHER" });
        Assert.Equal(new[] { false, false, true, false, true, true }, flags);
    }

    [Fact]
    public void EntryExists_UsesExpandedQuotedPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PowerDeskTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.True(PathLogic.EntryExists(dir));
            Assert.True(PathLogic.EntryExists($"\"{dir}\\\""));
            Assert.True(PathLogic.EntryExists(@"%SystemRoot%"));
            Assert.False(PathLogic.EntryExists(Path.Combine(dir, "missing")));
            Assert.False(PathLogic.EntryExists(""));
            Assert.False(PathLogic.EntryExists(null));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("\"C:\\Tools", false)]
    [InlineData("C:\\Tools<x>", false)]
    [InlineData("C:\\Tools|x", false)]
    [InlineData("C:\\Tools", true)]
    [InlineData("%USERPROFILE%\\bin", true)]
    [InlineData("\"C:\\Odd;Name\"", true)]
    public void ValidateNewEntry_RejectsImpossiblePaths(string value, bool ok)
    {
        var problem = PathLogic.ValidateNewEntry(value);
        Assert.Equal(ok, problem is null);
    }

    // ---------- ViewModel ----------

    [Fact]
    public void LoadPath_ReadsRawEntriesWithoutExpandingVariables()
    {
        var (vm, _, _, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);

        Assert.Equal(new[] { @"%USERPROFILE%\bin", @"C:\Tools" }, vm.Entries.Select(e => e.Value));
        Assert.False(vm.IsDirty);
        Assert.True(vm.HasEntries);
        Assert.Same(vm.Entries[0], vm.SelectedEntry);
        Assert.NotNull(vm.LastLoaded);
    }

    [Fact]
    public void AddEntry_AppendsSelectsMarksDirtyAndFlagsDuplicates()
    {
        var (vm, _, _, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);

        Assert.False(vm.AddEntryCommand.CanExecute(null));
        vm.NewEntry = @"c:\tools\";
        Assert.True(vm.AddEntryCommand.CanExecute(null));
        vm.AddEntryCommand.Execute(null);

        Assert.Equal(3, vm.EntryCount);
        Assert.True(vm.IsDirty);
        Assert.Equal(string.Empty, vm.NewEntry);
        Assert.Same(vm.Entries[2], vm.SelectedEntry);
        Assert.True(vm.Entries[2].IsDuplicate);
        Assert.False(vm.Entries[1].IsDuplicate);
        Assert.Equal(1, vm.DuplicateCount);
    }

    [Fact]
    public void AddEntry_RejectsInvalidInputWithoutChangingTheList()
    {
        var (vm, _, _, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        vm.NewEntry = "C:\\Bad|Path";
        vm.AddEntryCommand.Execute(null);
        Assert.Equal(2, vm.EntryCount);
        Assert.False(vm.IsDirty);
        Assert.Equal("C:\\Bad|Path", vm.NewEntry);
    }

    [Fact]
    public void MoveUpAndDown_ReorderAndKeepSelectionAndCanExecuteInSync()
    {
        var (vm, _, _, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        vm.NewEntry = @"C:\Third";
        vm.AddEntryCommand.Execute(null);
        vm.IsDirty = false;

        var third = vm.Entries[2];
        vm.SelectedEntry = third;
        Assert.True(vm.MoveSelectedUpCommand.CanExecute(null));
        Assert.False(vm.MoveSelectedDownCommand.CanExecute(null));

        vm.MoveSelectedUpCommand.Execute(null);
        Assert.Equal(new[] { @"%USERPROFILE%\bin", @"C:\Third", @"C:\Tools" }, vm.Entries.Select(e => e.Value));
        Assert.Same(third, vm.SelectedEntry);
        Assert.True(vm.IsDirty);
        Assert.True(vm.MoveSelectedDownCommand.CanExecute(null));

        vm.MoveSelectedUpCommand.Execute(null);
        Assert.Same(third, vm.Entries[0]);
        Assert.False(vm.MoveSelectedUpCommand.CanExecute(null));

        vm.MoveSelectedDownCommand.Execute(null);
        vm.MoveSelectedDownCommand.Execute(null);
        Assert.Same(third, vm.Entries[2]);
        Assert.False(vm.MoveSelectedDownCommand.CanExecute(null));
        Assert.Equal(@"%USERPROFILE%\bin;C:\Tools;C:\Third", vm.RawPath);
    }

    [Fact]
    public void RemoveSelectedEntry_SelectsNeighbourAndUpdatesCounts()
    {
        var (vm, _, _, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        vm.SelectedEntry = vm.Entries[0];
        Assert.True(vm.RemoveSelectedEntryCommand.CanExecute(null));

        vm.RemoveSelectedEntryCommand.Execute(null);
        Assert.Single(vm.Entries);
        Assert.Equal(@"C:\Tools", vm.SelectedEntry?.Value);
        Assert.True(vm.IsDirty);

        vm.RemoveSelectedEntryCommand.Execute(null);
        Assert.Empty(vm.Entries);
        Assert.Null(vm.SelectedEntry);
        Assert.False(vm.HasEntries);
        Assert.False(vm.RemoveSelectedEntryCommand.CanExecute(null));
        Assert.Equal(string.Empty, vm.RawPath);
    }

    [Fact]
    public void EditingAnEntry_ResetsValidationAndRecomputesDuplicates()
    {
        var (vm, _, _, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        var entry = vm.Entries[0];
        entry.IsValidated = true;
        entry.IsMissing = true;
        vm.IsDirty = false;

        entry.Value = @"C:\TOOLS";

        Assert.False(entry.IsValidated);
        Assert.False(entry.IsMissing);
        Assert.Equal("Unchecked", entry.MissingLabel);
        Assert.True(vm.IsDirty);
        Assert.True(vm.Entries[1].IsDuplicate);
        Assert.False(entry.IsDuplicate);
    }

    [Fact]
    public async Task Save_WritesJoinedPathTakesBackupAndClearsDirty()
    {
        var (vm, store, confirm, file) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        vm.NewEntry = @"C:\New";
        vm.AddEntryCommand.Execute(null);

        await vm.SavePathCommand.ExecuteAsync(null);

        Assert.Equal(1, confirm.Calls);
        var write = Assert.Single(store.Writes);
        Assert.Equal(PathScope.User, write.Scope);
        Assert.Equal(@"%USERPROFILE%\bin;C:\Tools;C:\New", write.Value);
        Assert.False(vm.IsDirty);

        var backup = Assert.Single(vm.Backups);
        Assert.Equal(PathScope.User, backup.Scope);
        Assert.Equal(@"%USERPROFILE%\bin;C:\Tools;", backup.Value);
        Assert.True(vm.HasBackups);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Save_UneditedPathDoesNotNormalizeOrBackItUp()
    {
        var (vm, store, confirm, file) = CreateViewModel();
        await vm.InitializeAsync();
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.Equal(0, confirm.Calls);
        Assert.Empty(store.Writes);
        Assert.EndsWith(";", store.Values[PathScope.User]);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Save_RestoredBackupIsCheckedAgainstTheCorrectScope()
    {
        var (vm, store, _, _) = CreateViewModel();
        await vm.InitializeAsync();
        vm.SelectedScope = PathScope.Machine;
        var userBefore = store.Values[PathScope.User];
        var machineBefore = store.Values[PathScope.Machine];

        vm.RestoreBackupCommand.Execute(new PathBackup { Scope = PathScope.User, Value = @"C:\Previous" });
        Assert.Empty(store.Writes);
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.Equal((PathScope.User, @"C:\Previous"), Assert.Single(store.Writes));
        Assert.Equal(userBefore, Assert.Single(vm.Backups).Value);
        Assert.Equal(machineBefore, store.Values[PathScope.Machine]);
    }

    [Fact]
    public async Task Save_PersistsRawBackupBeforeWriteAndUsesFreshBaselineAfterSuccess()
    {
        var (vm, store, _, file) = CreateViewModel();
        await vm.InitializeAsync();
        string? onDiskAtWrite = null;
        store.BeforeWrite = () => onDiskAtWrite = File.ReadAllText(file);
        vm.Entries[1].Value = @"C:\Next";
        await vm.SavePathCommand.ExecuteAsync(null);

        Assert.NotNull(onDiskAtWrite);
        using var json = System.Text.Json.JsonDocument.Parse(onDiskAtWrite);
        Assert.Equal(@"%USERPROFILE%\bin;C:\Tools;", json.RootElement.GetProperty("backups")[0].GetProperty("value").GetString());
        vm.Entries[1].Value = @"C:\Last";
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.Equal(2, store.Writes.Count);
        Assert.Equal(@"%USERPROFILE%\bin;C:\Next", vm.Backups[0].Value);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public async Task Save_WhenBackupFails_LeavesPathAndHistoryUntouchedAndCanRetry()
    {
        var (vm, store, _, file) = CreateViewModel();
        await vm.InitializeAsync();
        vm.Entries[1].Value = @"C:\Next";
        Directory.CreateDirectory(file + ".tmp");
        await vm.SavePathCommand.ExecuteAsync(null);

        Assert.Empty(store.Writes);
        Assert.Empty(vm.Backups);
        Assert.True(vm.IsDirty);
        Assert.False(vm.IsSaving);
        Assert.Equal(StatusKind.Error, _status.Kind);
        Directory.Delete(file + ".tmp");
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.Single(store.Writes);
        Assert.Single(vm.Backups);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public async Task Save_CorruptHistoryPreventsRegistryWrite()
    {
        var (vm, store, _, file) = CreateViewModel();
        Directory.CreateDirectory(_dir);
        const string corrupt = "{\"backups\":[null]}";
        await File.WriteAllTextAsync(file, corrupt);
        await vm.InitializeAsync();
        vm.Entries[0].Value = @"C:\Edit";
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.Equal(corrupt, await File.ReadAllTextAsync(file));
        Assert.True(vm.IsDirty);
        Assert.Empty(store.Writes);
        Assert.Empty(vm.Backups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_ExternalChangeBeforeOrDuringBackup_PreservesBothValues(bool afterBackup)
    {
        var (vm, store, _, _) = CreateViewModel();
        await vm.InitializeAsync();
        vm.Entries[1].Value = @"C:\Draft";
        void ExternalChange() => store.Values[PathScope.User] = @"C:\External";
        if (afterBackup) store.BeforeWrite = ExternalChange;
        else ExternalChange();
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.Empty(store.Writes);
        Assert.Equal(@"C:\External", store.Values[PathScope.User]);
        Assert.True(vm.IsDirty);
        Assert.Equal(@"C:\Draft", vm.Entries[1].Value);
        Assert.Equal(afterBackup, vm.HasBackups);
        Assert.Equal(StatusKind.Warning, _status.Kind);
    }

    [Fact]
    public async Task Save_RegistryFailureKeepsRealBackupAndRetryDoesNotDuplicateIt()
    {
        var (vm, store, _, file) = CreateViewModel();
        await vm.InitializeAsync();
        vm.Entries[1].Value = @"C:\Draft";
        store.BeforeWrite = () => throw new UnauthorizedAccessException();
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.Empty(store.Writes);
        Assert.True(vm.IsDirty);
        Assert.True(File.Exists(file));
        Assert.Single(vm.Backups);
        store.BeforeWrite = null;
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.Single(vm.Backups);
        Assert.Single(store.Writes);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public async Task Save_EditDuringWriteStillShowsAsUnsaved()
    {
        var (vm, store, _, _) = CreateViewModel();
        await vm.InitializeAsync();
        vm.Entries[1].Value = @"C:\First";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        store.BeforeWrite = () =>
        {
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        };
        var pending = vm.SavePathCommand.ExecuteAsync(null);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.SavePathCommand.CanExecute(null));
            vm.Entries[1].Value = @"C:\Later";
            vm.LoadPathCommand.Execute(null);
        }
        finally { release.Set(); }
        await pending;
        Assert.True(vm.IsDirty);
        Assert.Equal(@"C:\Later", vm.Entries[1].Value);
        Assert.EndsWith(@"C:\First", Assert.Single(store.Writes).Value);
    }

    [Fact]
    public async Task FailedReloadOrRestore_KeepsDraftAndDisablesUnsafeSave()
    {
        var (vm, store, _, _) = CreateViewModel();
        await vm.InitializeAsync();
        vm.Entries[1].Value = @"C:\Draft";
        store.FailRead = true;
        vm.LoadPathCommand.Execute(null);
        vm.LoadPathCommand.Execute(null);
        vm.RestoreBackupCommand.Execute(new PathBackup { Scope = PathScope.Machine, Value = "other" });
        Assert.False(vm.SavePathCommand.CanExecute(null));
        Assert.True(vm.IsDirty);
        Assert.Equal(PathScope.User, vm.SelectedScope);
        Assert.Equal(@"C:\Draft", vm.Entries[1].Value);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task DeleteBackup_OnlyRemovesItAfterPersistence()
    {
        var (vm, store, _, file) = CreateViewModel();
        await vm.InitializeAsync();
        vm.Entries[1].Value = @"C:\Next";
        await vm.SavePathCommand.ExecuteAsync(null);
        var backup = Assert.Single(vm.Backups);
        Directory.CreateDirectory(file + ".tmp");
        await vm.DeleteBackupCommand.ExecuteAsync(backup);
        Assert.Same(backup, Assert.Single(vm.Backups));
        Assert.Equal(StatusKind.Warning, _status.Kind);
        Directory.Delete(file + ".tmp");
        await vm.DeleteBackupCommand.ExecuteAsync(backup);
        Assert.Empty(vm.Backups);
        Assert.Single(store.Writes);
        var saved = await new JsonStorageService(new NullLogger()).LoadAsync(file, () => new PathEditorSettings());
        Assert.Empty(saved.Backups);
    }

    [Fact]
    public async Task Save_ValidatesInlineEditsAndRequiresExplicitConfirmationToClear()
    {
        var (vm, store, confirm, _) = CreateViewModel();
        await vm.InitializeAsync();
        vm.Entries[0].Value = "\"unbalanced";
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.Equal(0, confirm.Calls);
        Assert.Empty(store.Writes);
        vm.RemoveSelectedEntryCommand.Execute(null);
        vm.RemoveSelectedEntryCommand.Execute(null);
        Assert.Empty(vm.Entries);
        confirm.Answer = false;
        await vm.SavePathCommand.ExecuteAsync(null);
        Assert.True(confirm.Destructive);
        Assert.Empty(store.Writes);
        Assert.True(vm.IsDirty);
    }

    [Fact]
    public async Task Save_IsCancelledByConfirmation()
    {
        var (vm, store, confirm, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        vm.NewEntry = @"C:\New";
        vm.AddEntryCommand.Execute(null);
        confirm.Answer = false;

        await vm.SavePathCommand.ExecuteAsync(null);

        Assert.Empty(store.Writes);
        Assert.True(vm.IsDirty);
        Assert.Empty(vm.Backups);
    }

    [Fact]
    public void WithBackup_SkipsIdenticalConsecutiveValuesAndCapsHistory()
    {
        var now = DateTime.Now;
        var history = PathLogic.WithBackup([], PathScope.User, "A", now);
        history = PathLogic.WithBackup(history, PathScope.User, "A", now);
        history = PathLogic.WithBackup(history, PathScope.Machine, "A", now);
        Assert.Equal(2, history.Count);
        Assert.Equal(PathScope.Machine, history[0].Scope);

        for (var i = 0; i < 40; i++)
            history = PathLogic.WithBackup(history, PathScope.User, $"value {i}", now);
        Assert.Equal(PathLogic.MaxBackups, history.Count);
        Assert.Equal("value 39", history[0].Value);
    }

    [Fact]
    public void RestoreBackup_LoadsEntriesIntoEditorWithoutWriting()
    {
        var (vm, store, _, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        var backup = new PathBackup { Scope = PathScope.Machine, Value = @"%SystemRoot%\system32;C:\Old" };
        vm.Backups.Add(backup);

        vm.RestoreBackupCommand.Execute(backup);

        Assert.Equal(PathScope.Machine, vm.SelectedScope);
        Assert.Equal(new[] { @"%SystemRoot%\system32", @"C:\Old" }, vm.Entries.Select(e => e.Value));
        Assert.True(vm.IsDirty);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public void SwitchingScope_LoadsThatScopeAndConfirmsWhenDirty()
    {
        var (vm, _, confirm, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        vm.SelectedScope = PathScope.Machine;
        Assert.Equal(0, confirm.Calls);
        Assert.Equal(3, vm.EntryCount);
        Assert.Equal(@"%SystemRoot%\system32", vm.Entries[0].Value);
        Assert.Equal(new PermissionService().IsAdministrator, vm.SavePathCommand.CanExecute(null));
        Assert.Equal(!new PermissionService().IsAdministrator, vm.ShowAdminHint);

        vm.NewEntry = @"C:\Extra";
        vm.AddEntryCommand.Execute(null);
        vm.SelectedScope = PathScope.User;
        Assert.Equal(1, confirm.Calls);
        Assert.Equal(2, vm.EntryCount);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public void Reload_WhenDirtyAndDeclined_KeepsEdits()
    {
        var (vm, _, confirm, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        vm.NewEntry = @"C:\Extra";
        vm.AddEntryCommand.Execute(null);
        confirm.Answer = false;

        vm.LoadPathCommand.Execute(null);

        Assert.Equal(1, confirm.Calls);
        Assert.Equal(3, vm.EntryCount);
        Assert.True(vm.IsDirty);
    }

    [Fact]
    public async Task ValidateEntries_MarksMissingFoldersOffTheUiThread()
    {
        var (vm, store, _, _) = CreateViewModel();
        var dir = Path.Combine(Path.GetTempPath(), "PowerDeskTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            store.Values[PathScope.User] = $"{dir};{Path.Combine(dir, "missing")}";
            vm.LoadPathCommand.Execute(null);

            await vm.ValidateEntriesCommand.ExecuteAsync(null);

            Assert.All(vm.Entries, e => Assert.True(e.IsValidated));
            Assert.False(vm.Entries[0].IsMissing);
            Assert.True(vm.Entries[1].IsMissing);
            Assert.Equal("OK", vm.Entries[0].MissingLabel);
            Assert.Equal("Missing", vm.Entries[1].MissingLabel);
            Assert.Equal(1, vm.MissingCount);
            Assert.False(vm.IsValidating);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- drag-drop ----------

    [Fact]
    public void ResolveDropFolders_FoldersAsIsFilesToParentDedupedMissingIgnored()
    {
        // Like Directory.Exists, the fake tolerates a trailing separator.
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Tools", @"C:\Other" };
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Tools\app.exe", @"C:\Bin\x.cmd" };

        var (folders, ignored) = PathLogic.ResolveDropFolders(
            new[] { @"C:\Tools\", @"C:\Tools\app.exe", @"c:\tools", @"C:\Bin\x.cmd", @"C:\Other\", @"C:\Nope", "" },
            p => dirs.Contains(p.TrimEnd('\\')), files.Contains);

        Assert.Equal(new[] { @"C:\Tools", @"C:\Bin", @"C:\Other" }, folders);
        Assert.Equal(1, ignored);

        var (none, noneIgnored) = PathLogic.ResolveDropFolders(null, _ => false, _ => false);
        Assert.Empty(none);
        Assert.Equal(0, noneIgnored);
    }

    [Fact]
    public void AddEntriesFromDrop_AppendsFoldersMarksDirtyAndReportsCount()
    {
        var (vm, _, _, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        var dir = Path.Combine(Path.GetTempPath(), "PowerDeskTests", Guid.NewGuid().ToString("N"));
        var sub = Path.Combine(dir, "sub");
        Directory.CreateDirectory(sub);
        var exe = Path.Combine(sub, "tool.exe");
        File.WriteAllText(exe, "x");
        try
        {
            var added = vm.AddEntriesFromDrop(new[] { dir, exe, Path.Combine(dir, "missing") });

            Assert.Equal(2, added);
            Assert.Equal(4, vm.EntryCount);
            Assert.Equal(dir, vm.Entries[2].Value);
            Assert.Equal(sub, vm.Entries[3].Value);
            Assert.Same(vm.Entries[3], vm.SelectedEntry);
            Assert.True(vm.IsDirty);
            Assert.True(vm.RemoveSelectedEntryCommand.CanExecute(null));

            // A second drop of the same folder is appended but flagged as a duplicate.
            Assert.Equal(1, vm.AddEntriesFromDrop(new[] { dir + "\\" }));
            Assert.True(vm.Entries[4].IsDuplicate);
            Assert.Equal(1, vm.DuplicateCount);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AddEntriesFromDrop_NothingUsable_LeavesListUntouched()
    {
        var (vm, _, _, _) = CreateViewModel();
        vm.LoadPathCommand.Execute(null);
        Assert.Equal(0, vm.AddEntriesFromDrop(new[] { Path.Combine(Path.GetTempPath(), "PowerDeskTests", Guid.NewGuid().ToString("N")) }));
        Assert.Equal(0, vm.AddEntriesFromDrop(null));
        Assert.Equal(2, vm.EntryCount);
        Assert.False(vm.IsDirty);
    }
}
