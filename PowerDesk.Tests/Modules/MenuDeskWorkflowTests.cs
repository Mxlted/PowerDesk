using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.MenuDesk.Models;
using PowerDesk.Modules.MenuDesk.Services;
using PowerDesk.Modules.MenuDesk.ViewModels;

namespace PowerDesk.Tests.Modules;

public sealed class MenuDeskWorkflowTests
{
    private const string AppId = "{11111111-2222-3333-4444-555555555555}";
    private const string ExtensionId = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}";

    private static readonly MenuSwitch OnFolders = new(MenuSwitchKind.Command, "Directory", "Tool");
    private static readonly MenuSwitch OnBackground = new(MenuSwitchKind.Command, @"Directory\Background", "Tool");
    private static readonly MenuSwitch App = new(MenuSwitchKind.Component, "", AppId);
    private static readonly MenuSwitch Extension = new(MenuSwitchKind.Component, "", ExtensionId);
    private static readonly MenuSwitch Windows = new(MenuSwitchKind.Command, "*", "WindowsTool");

    private static Task RunAsync(Func<Fixture, Task> test) => WpfTest.RunAsync(async () =>
    {
        using var fixture = new Fixture();
        try { await test(fixture); }
        finally { await fixture.FinishSavesAsync(); }
    }, timeoutSeconds: 20);

    private sealed record Row(string Name, MenuEntryKind Kind, bool IsWindows, params (string Class, MenuSwitch? Switch)[] Places)
    {
        public bool IsMissing { get; init; }
    }

    /// <summary>A pretend Windows. Scans return new rows each time, so tests cannot share state with the list by accident.</summary>
    private sealed class Fixture : IDisposable, IConfirmationService, IMenuSystem
    {
        private static readonly NullLogger _log = new();
        // Shared as in the app, so that reopening waits for a save that is still running.
        private readonly JsonStorageService _storage = new(_log);
        private readonly string _dir = Directory.CreateTempSubdirectory("PowerDeskTests-").FullName;
        public string FilePath => Path.Combine(_dir, "settings.json");
        public void Dispose() => Directory.Delete(_dir, recursive: true);

        public readonly StatusService Status = new();
        public readonly RecentActionsService Recent = new();
        public readonly Dictionary<MenuSwitch, MenuSwitchState> Live = [];
        public readonly List<Row> Rows =
        [
            new("Tool", MenuEntryKind.Command, false, ("Directory", OnFolders), (@"Directory\Background", OnBackground)),
            new("Sender", MenuEntryKind.App, false, ("*", App), (".txt", App)),
            new("Archiver", MenuEntryKind.Extension, false, ("*", Extension)),
            new("Windows tool", MenuEntryKind.Command, true, ("*", Windows)),
            new("Fixed", MenuEntryKind.Extension, true, ("Drive", null)),
        ];
        public readonly List<string> Writes = [];
        public readonly List<string> Prompts = [];
        public readonly List<string> Incomplete = [];
        public int Scans, Notified, Restarts;
        public bool Confirmed = true;
        public Action? DuringPrompt;
        public Action? DuringScan;
        public Action? DuringRestart;
        public Func<MenuSwitch, bool>? IgnoreWrite;
        public Func<MenuSwitch, Exception?>? FailWrite;
        public Exception? FailRestart;
        public DateTime? ExplorerStarted { get; set; } = DateTime.Now.AddHours(-1);

        public Fixture()
        {
            foreach (var key in new[] { OnFolders, OnBackground, App, Extension, Windows }) Live[key] = new(true, false, false, key.Key);
        }

        public bool Confirm(string message, string title, string action, bool destructive = false)
        {
            Prompts.Add(title);
            DuringPrompt?.Invoke();
            return Confirmed;
        }

        public async Task<MenuDeskViewModel> OpenAsync(bool scan = true)
        {
            var vm = new MenuDeskViewModel(_log, _storage, Status, Recent, this, FilePath, this);
            await vm.InitializeAsync();
            if (scan) await vm.ShowAsync();
            return vm;
        }

        /// <summary>Lets saves that nothing awaits finish before the folder goes away.</summary>
        public Task FinishSavesAsync() => _storage.LoadAsync(Path.Combine(_dir, "none.json"), () => new object());

        public MenuScan Scan()
        {
            Scans++;
            DuringScan?.Invoke();
            // As in Windows, what is no longer installed is only listed while PowerDesk's value is still there.
            return new(Rows.Where(row => !row.IsMissing || row.Places.Any(p => Live[p.Switch!].IsOurs)).Select(row => new MenuEntry
            {
                Id = row.Name, Name = row.Name, Kind = row.Kind, IsWindows = row.IsWindows, IsMissing = row.IsMissing, Publisher = row.Name + " Inc.",
                Placements = MenuDeskLogic.Placements(row.Places.Select(p => (MenuDeskLogic.ClassFor(p.Class), Locate(p.Class, p.Switch)))),
            }).ToList(), Incomplete.ToList());
        }

        private MenuLocation Locate(string cls, MenuSwitch? key)
        {
            var types = MenuDeskLogic.ClassFor(cls).FileTypes;
            if (key is null) return new() { IsOn = true, LockReason = "Part of Explorer.", FileTypes = types };
            var state = Live[key];
            return new() { Switch = key, IsOn = state.IsOn, IsOurs = state.IsOurs, Target = state.Target, FileTypes = types };
        }

        public MenuSwitchState? Read(MenuSwitch target) => Live.GetValueOrDefault(target);

        public void Write(MenuSwitch target, bool on, string name)
        {
            if (FailWrite?.Invoke(target) is { } error) throw error;
            Writes.Add($"{(on ? "on" : "off")} {target.Key} {name}");
            if (IgnoreWrite?.Invoke(target) == true) return;
            Live[target] = Live[target] with { IsOn = on, IsOurs = !on && target.Original is null, Original = on ? null : target.Original };
        }

        public void NotifyChanged() => Notified++;

        public void RestartExplorer()
        {
            Restarts++;
            DuringRestart?.Invoke();
            if (FailRestart is not null) throw FailRestart;
            ExplorerStarted = DateTime.Now.AddSeconds(1);
        }
    }

    private static MenuEntry Find(MenuDeskViewModel vm, string name) => vm.Entries.Single(e => e.Name == name);
    private static string[] Visible(MenuDeskViewModel vm) => vm.EntriesView.Cast<MenuEntry>().Select(e => e.Name).ToArray();

    // ------------------------------------------------------------------ scan and filters

    [Fact]
    public Task FirstVisit_ScansOnceAndHidesWindowsEntries() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync(scan: false);
        Assert.Equal((0, false), (f.Scans, vm.HasScan));

        await vm.ShowAsync();
        await vm.ShowAsync();

        Assert.Equal(1, f.Scans);
        Assert.Equal(["Archiver", "Sender", "Tool"], Visible(vm));
        Assert.Equal((3, 3, 0, 0), (vm.EntryCount, vm.OnCount, vm.OffCount, vm.ChangedCount));
        Assert.Equal("Scan complete. 3 menu entries.", f.Status.Message); // The same number as on the page.
        Assert.NotNull(vm.LastScan);

        vm.ShowWindowsEntries = true;
        Assert.Equal(5, vm.EntryCount);
        Assert.True((await f.OpenAsync(scan: false)).ShowWindowsEntries);
    });

    [Fact]
    public Task Filters_MatchPlacesStateAndFileTypes() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Tool"));

        vm.PlaceFilter = MenuPlaces.Desktop; // The desktop also shows the entries of a folder's background.
        Assert.Equal(["Tool"], Visible(vm));
        vm.PlaceFilter = MenuPlaces.None;
        vm.SearchText = " .TXT ";
        Assert.Equal(["Sender"], Visible(vm));
        vm.SearchText = "inc.";
        vm.StateFilter = MenuStateFilter.On;
        Assert.Equal(["Archiver", "Sender"], Visible(vm));
        vm.StateFilter = MenuStateFilter.Off;
        Assert.Equal(["Tool"], Visible(vm));
    });

    [Fact]
    public Task Rescan_ClearsTheSelectionWhenTheFilterNowHidesIt() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        vm.StateFilter = MenuStateFilter.On;
        vm.SelectedEntry = Find(vm, "Sender");
        f.Live[App] = f.Live[App] with { IsOn = false };

        await vm.RescanAsync();

        Assert.Equal(["Archiver", "Tool"], Visible(vm));
        Assert.Null(vm.SelectedEntry);
    });

    [Fact]
    public Task Scan_KeepsTheSelectionAndPreviousRowsWhenItFails() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        vm.SelectedEntry = Find(vm, "Sender");
        await vm.RescanAsync();
        Assert.Same(Find(vm, "Sender"), vm.SelectedEntry);

        f.Incomplete.Add("app packages");
        await vm.RescanAsync();
        Assert.Contains("app packages", vm.ScanWarning);
        f.IgnoreWrite = _ => true;
        await vm.ToggleAsync(Find(vm, "Sender")); // Scans again, but the outcome of the change is what counts.
        Assert.Equal(MenuController.Unverified, f.Status.Message);
        Assert.Contains("app packages", vm.ScanWarning);

        f.DuringScan = () => throw new IOException("Unavailable");
        await vm.RescanAsync();
        Assert.Equal((5, StatusKind.Error), (vm.Entries.Count, f.Status.Kind));
        Assert.Contains("previous results", vm.ScanWarning);

        (f.DuringScan, _) = (null, f.Incomplete.Remove("app packages"));
        await vm.RescanAsync();
        Assert.Null(vm.ScanWarning);
    });

    [Fact]
    public Task Scan_RequestedDuringAnotherRunsAgainAndStopsAtShutdown() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        using var release = new ManualResetEventSlim();
        f.DuringScan = () => release.Wait(TimeSpan.FromSeconds(10));
        var first = vm.RescanAsync();
        f.Rows.RemoveAt(0);
        await vm.RescanAsync();
        release.Set();
        await first;
        Assert.Equal((3, 4), (f.Scans, vm.Entries.Count));

        release.Reset();
        var late = vm.RescanAsync();
        f.Rows.Clear();
        await vm.ShutdownAsync();
        release.Set();
        await late;
        Assert.Equal((4, 4), (f.Scans, vm.Entries.Count));
    });

    // ------------------------------------------------------------------ changes

    [Fact]
    public Task Toggle_ChangesEveryPlaceAndUndoSurvivesARestart() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Tool"));

        Assert.Equal(["off Tool Tool", "off Tool Tool"], f.Writes);
        Assert.Equal((1, 0), (f.Notified, f.Prompts.Count));
        Assert.Equal(("Off", true, 1, 1), (Find(vm, "Tool").StatusLabel, Find(vm, "Tool").IsOurs, vm.OffCount, vm.ChangedCount));
        Assert.Equal((StatusKind.Success, "Turned off: Tool."), (f.Status.Kind, f.Status.Message));
        Assert.Null(vm.RestartNotice);

        vm = await f.OpenAsync();
        Assert.True(vm.UndoLastCommand.CanExecute(null));
        await vm.UndoLastAsync();

        Assert.True(f.Live[OnFolders].IsOn && f.Live[OnBackground].IsOn);
        Assert.Equal(["Undo · On", "Off"], vm.History.Select(h => h.Change));
        Assert.False(vm.UndoLastCommand.CanExecute(null));
        Assert.False((await f.OpenAsync()).UndoLastCommand.CanExecute(null));
    });

    [Fact]
    public Task TogglePlace_LeavesOtherPlacesAlone() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        var tool = Find(vm, "Tool");
        await vm.TogglePlaceAsync(tool.Placements.Single(p => p.Places == MenuPlaces.Folders));

        Assert.Equal((false, true, "Partly on"), (f.Live[OnFolders].IsOn, f.Live[OnBackground].IsOn, tool.StatusLabel));
        Assert.Equal("Tool (Folders)", vm.History[0].EntryName);

        await vm.ToggleAsync(tool); // Partly on still counts as on, so this turns off the rest.
        Assert.Equal("Off", tool.StatusLabel);
        await vm.ToggleAsync(tool);
        Assert.Equal("On", tool.StatusLabel);

        // One value covers every place of an app, so there is nothing to switch one by one.
        f.Writes.Clear();
        await vm.TogglePlaceAsync(Find(vm, "Sender").Placements[0]);
        await vm.TogglePlaceAsync(new MenuPlacement());
        Assert.Empty(f.Writes);
    });

    [Fact]
    public Task Extension_AsksFirstBecauseTheWholeExtensionStops() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        f.Confirmed = false;
        await vm.ToggleAsync(Find(vm, "Archiver"));
        Assert.Equal((1, 0, 0), (f.Prompts.Count, f.Writes.Count, vm.History.Count));

        f.Confirmed = true;
        await vm.ToggleAsync(Find(vm, "Archiver"));
        Assert.Equal(["off " + ExtensionId + " Archiver"], f.Writes);

        await vm.ToggleAsync(Find(vm, "Archiver"));
        await vm.ToggleAsync(Find(vm, "Sender"));
        Assert.Equal(2, f.Prompts.Count); // Not for turning back on, nor for an app's menu command.
    });

    [Fact]
    public Task StaleOrLockedRows_AreRefused() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        vm.ShowWindowsEntries = true;
        await vm.ToggleAsync(Find(vm, "Fixed"));
        Assert.Equal((StatusKind.Warning, "Part of Explorer."), (f.Status.Kind, f.Status.Message));

        var old = Find(vm, "Tool");
        await vm.RescanAsync();
        await vm.ToggleAsync(old);
        Assert.Contains("out of date", f.Status.Message);

        // Another app took over the command, and something else turned Windows' entry off.
        f.Live[OnFolders] = f.Live[OnFolders] with { Target = "different.exe" };
        f.Live[Windows] = f.Live[Windows] with { IsOn = false };
        await vm.TurnOffAsync(vm.Entries.Where(e => e.Name is "Tool" or "Windows tool").ToList());

        Assert.Equal(["off Tool Tool"], f.Writes); // Only the folder background still matched.
        Assert.Equal((StatusKind.Warning, true), (f.Status.Kind, f.Status.Message.StartsWith("Only part of this changed.")));
        Assert.Equal([OnBackground], vm.History.Single().Switches);
        Assert.False(Find(vm, "Windows tool").IsOn); // The list caught up by scanning again.
    });

    [Fact]
    public Task FailedWrites_AreReportedAndNeverRecorded() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        f.IgnoreWrite = _ => true;
        await vm.ToggleAsync(Find(vm, "Tool"));
        Assert.Equal((MenuController.Unverified, StatusKind.Warning, 0), (f.Status.Message, f.Status.Kind, vm.History.Count));

        f.IgnoreWrite = null;
        f.FailWrite = _ => new UnauthorizedAccessException("Secret detail");
        await vm.ToggleAsync(Find(vm, "Tool"));
        Assert.Contains("Windows denied", f.Status.Message);
        Assert.Equal(("On", 0, 3), (Find(vm, "Tool").StatusLabel, vm.History.Count, f.Scans));

        f.FailWrite = key => key == OnFolders ? new InvalidOperationException("Busy") : null;
        await vm.ToggleAsync(Find(vm, "Tool"));
        Assert.Equal(("Partly on", 1), (Find(vm, "Tool").StatusLabel, vm.History.Single().Switches.Count));
        Assert.Equal("Only part of this changed. Busy", f.Status.Message);
    });

    [Fact]
    public Task FailedSave_StaysInTheStatusBar() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Sender"));
        using var locked = new FileStream(f.FilePath, FileMode.Open, FileAccess.Read, FileShare.None);

        await vm.ToggleAsync(Find(vm, "Tool"));
        Assert.False(f.Live[OnFolders].IsOn);
        Assert.Equal((StatusKind.Warning, "MenuDesk settings could not be saved."), (f.Status.Kind, f.Status.Message));

        f.Status.Set("Ready");
        await vm.RestartExplorerAsync();
        Assert.Equal((null, StatusKind.Warning), (vm.RestartNotice, f.Status.Kind));
    });

    [Fact]
    public Task Shutdown_WaitsForWorkThatMustNotStopHalfway() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        using var release = new ManualResetEventSlim();
        f.FailWrite = _ => { release.Wait(TimeSpan.FromSeconds(10)); return null; };
        await StopDuring(() => vm.ToggleAsync(Find(vm, "Sender")));

        vm = await f.OpenAsync();
        Assert.Equal([App], vm.History.Single().Switches);
        f.DuringRestart = () => release.Wait(TimeSpan.FromSeconds(10));
        await StopDuring(vm.RestartExplorerAsync); // Until this is done there is no taskbar.
        Assert.Null((await f.OpenAsync(scan: false)).RestartNotice);

        async Task StopDuring(Func<Task> start)
        {
            release.Reset(); // Before the work starts, or it could run straight through.
            var work = start();
            var shutdown = vm.ShutdownAsync();
            Assert.NotSame(shutdown, await Task.WhenAny(shutdown, Task.Delay(300)));
            release.Set();
            await shutdown;
            await work;
        }
    });

    [Fact]
    public Task ChangesDuringAPrompt_WaitTheirTurn() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        f.DuringPrompt = () =>
        {
            Assert.True(vm.IsBusy);
            _ = vm.ToggleAsync(Find(vm, "Tool"));
            _ = vm.RescanAsync();
        };
        await vm.ToggleAsync(Find(vm, "Archiver"));

        Assert.Equal(["off " + ExtensionId + " Archiver"], f.Writes);
        Assert.Equal((2, false), (f.Scans, vm.IsBusy)); // The rescan ran once the change was done.
        Assert.StartsWith("Turned off: Archiver", f.Status.Message);
    });

    // ------------------------------------------------------------------ bulk, undo and restore

    [Fact]
    public Task Bulk_IsConfirmedAndUndoneAsAGroup() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        vm.ShowWindowsEntries = true;
        f.Confirmed = false;
        await vm.TurnOffAsync(vm.Entries.ToList());
        await vm.TurnOffAsync(null);
        Assert.Empty(f.Writes);

        f.Confirmed = true;
        await vm.TurnOffAsync(vm.Entries.ToList());
        Assert.Equal((5, 1, 1), (f.Writes.Count, vm.History.Count, f.Notified));
        Assert.Equal(("Tool, Sender and 2 more", 4), (vm.History[0].EntryName, vm.ChangedCount));

        await vm.UndoLastAsync();
        Assert.All(f.Live.Values, state => Assert.True(state.IsOn));
        Assert.Equal((5, 0), (vm.OnCount, vm.ChangedCount));

        await vm.TurnOnAsync(vm.Entries.ToList());
        Assert.Equal((StatusKind.Info, 10), (f.Status.Kind, f.Writes.Count));
    });

    [Fact]
    public Task Undo_FinishesAfterAPartialFailure() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Tool"));
        f.FailWrite = key => key == OnFolders ? new InvalidOperationException("Busy") : null;
        await vm.UndoLastAsync();
        Assert.Equal((false, true), (f.Live[OnFolders].IsOn, f.Live[OnBackground].IsOn));
        Assert.True(vm.UndoLastCommand.CanExecute(null));

        f.FailWrite = null;
        await vm.UndoLastAsync();
        Assert.True(f.Live[OnFolders].IsOn);
        Assert.False(vm.UndoLastCommand.CanExecute(null));
    });

    [Fact]
    public Task Undo_AcceptsAnEntryThatIsAlreadyRestoredOrGone() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Tool"));
        f.Live[OnFolders] = f.Live[OnFolders] with { IsOn = true, IsOurs = false };
        f.Live.Remove(OnBackground);
        f.Rows.RemoveAt(0);
        f.Writes.Clear();

        await vm.UndoLastAsync();

        Assert.Equal((0, StatusKind.Info), (f.Writes.Count, f.Status.Kind));
        Assert.False(vm.UndoLastCommand.CanExecute(null));
        Assert.DoesNotContain(vm.Entries, e => e.Name == "Tool");
    });

    [Fact]
    public Task Undo_MovesPastAnEntryThatIsGone() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Sender"));
        await vm.ToggleAsync(Find(vm, "Tool"));
        await vm.ToggleAsync(Find(vm, "Tool"));
        f.Live.Remove(OnFolders);
        f.Live.Remove(OnBackground);
        f.Rows.RemoveAt(0);

        await vm.UndoLastAsync(); // Tool would go off again, but there is nothing left to turn off.
        Assert.Equal((StatusKind.Info, "Nothing left to turn off."), (f.Status.Kind, f.Status.Message));
        await vm.UndoLastAsync();
        await vm.UndoLastAsync();

        Assert.True(f.Live[App].IsOn);
        Assert.False(vm.UndoLastCommand.CanExecute(null));
    });

    [Fact]
    public Task Undo_PutsBackAnotherToolsValueAfterARestart() => RunAsync(async f =>
    {
        f.Live[Extension] = f.Live[Extension] with { IsOn = false, Original = "Blocked by hand" };
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Archiver"));
        Assert.True(f.Live[Extension].IsOn);

        vm = await f.OpenAsync();
        await vm.UndoLastAsync();

        Assert.Equal((false, false, "Blocked by hand"), (f.Live[Extension].IsOn, f.Live[Extension].IsOurs, f.Live[Extension].Original));
        Assert.Equal(("Off", 0), (Find(vm, "Archiver").StatusLabel, vm.ChangedCount));
    });

    [Fact]
    public Task RestoreAll_DropsWhatIsNoLongerInstalledUntilUndo() => RunAsync(async f =>
    {
        var old = new MenuSwitch(MenuSwitchKind.Component, "", "{99999999-2222-3333-4444-555555555555}");
        f.Rows.Add(new("Old tool", MenuEntryKind.Extension, false, ("*", old)) { IsMissing = true });
        f.Live[old] = new(false, true, false, "");
        var vm = await f.OpenAsync();

        await vm.RestoreAllAsync();
        Assert.DoesNotContain(vm.Entries, e => e.Name == "Old tool");

        await vm.UndoLastAsync();
        Assert.Equal(("Off", 1), (Find(vm, "Old tool").StatusLabel, vm.ChangedCount));
        Assert.True(vm.RestoreAllCommand.CanExecute(null));
    });

    [Fact]
    public Task RestoreAll_CoversHiddenRowsAndKeepsOtherToolsChanges() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        Assert.False(vm.RestoreAllCommand.CanExecute(null));
        vm.ShowWindowsEntries = true;
        await vm.TurnOffAsync(vm.Entries.Where(e => e.Name is "Tool" or "Windows tool").ToList());
        f.Live[Extension] = f.Live[Extension] with { IsOn = false }; // Blocked by something else.
        vm.ShowWindowsEntries = false;
        await vm.RescanAsync();
        Assert.Contains("Windows tool", Visible(vm)); // Turned off here, so it stays listed.
        vm.SearchText = "nothing matches this";
        vm.History.Clear(); // The marks in the registry are enough.

        await vm.RestoreAllAsync();

        Assert.Equal([Extension], f.Live.Where(x => !x.Value.IsOn).Select(x => x.Key));
        Assert.Equal((0, false), (vm.ChangedCount, vm.RestoreAllCommand.CanExecute(null)));
        Assert.Equal("Turned on: 2 entries.", f.Status.Message);
    });

    // ------------------------------------------------------------------ restarting Explorer

    [Fact]
    public Task RestartNotice_LastsUntilExplorerReadsTheChange() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Sender"));
        Assert.Contains("1 change", vm.RestartNotice);
        Assert.Contains("Restart File Explorer", f.Status.Message);
        await vm.ToggleAsync(Find(vm, "Sender")); // Back to what Explorer still has.
        Assert.Null(vm.RestartNotice);

        await vm.ToggleAsync(Find(vm, "Sender"));
        await vm.ToggleAsync(Find(vm, "Archiver"));
        vm = await f.OpenAsync();
        Assert.Contains("2 changes", vm.RestartNotice);

        f.ExplorerStarted = null; // Unknown, so keep the notice.
        await vm.ShowAsync();
        Assert.NotNull(vm.RestartNotice);

        f.ExplorerStarted = DateTime.Now.AddSeconds(1); // Restarted outside PowerDesk.
        await vm.ShowAsync();
        Assert.Null(vm.RestartNotice);
        await vm.ToggleAsync(Find(vm, "Sender"));
        Assert.Contains("1 change", vm.RestartNotice);
    });

    [Fact]
    public Task RestartExplorer_AsksAndReportsFailure() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        Assert.False(vm.RestartExplorerCommand.CanExecute(null));
        await vm.ToggleAsync(Find(vm, "Sender"));
        f.Confirmed = false;
        await vm.RestartExplorerAsync();
        Assert.Equal(0, f.Restarts);

        f.Confirmed = true;
        f.FailRestart = new InvalidOperationException("Finish any copies.");
        await vm.RestartExplorerAsync();
        Assert.Equal((StatusKind.Error, "Finish any copies."), (f.Status.Kind, f.Status.Message));
        Assert.True(vm.RestartExplorerCommand.CanExecute(null));

        f.FailRestart = null;
        await vm.RestartExplorerAsync();
        Assert.Equal((2, null, false), (f.Restarts, vm.RestartNotice, vm.IsBusy));
        Assert.Null((await f.OpenAsync()).RestartNotice);
    });

    // ------------------------------------------------------------------ settings

    [Theory]
    [InlineData("{ broken")]
    [InlineData("""{ "history": [ null ] }""")]
    [InlineData("""{ "history": [ { "switches": [ null ] } ] }""")]
    [InlineData("""{ "history": [ { "switches": [ { "kind": 0 } ] } ] }""")]
    [InlineData("""{ "history": [ { "switches": [ { "kind": 9, "class": "*", "key": "Tool" } ] } ] }""")]
    public Task DamagedSettings_AreNeverOverwritten(string content) => RunAsync(async f =>
    {
        File.WriteAllText(f.FilePath, content);
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Tool"));

        Assert.False(f.Live[OnFolders].IsOn); // Changes and undo still work for this session.
        Assert.Single(vm.History);
        Assert.Contains(content, Directory.GetFiles(Path.GetDirectoryName(f.FilePath)!).Select(File.ReadAllText));
    });

    [Fact]
    public Task History_KeepsTheLatestChanges() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        for (var i = 0; i < MenuDeskLogic.HistoryLimit; i++) vm.History.Add(new() { EntryName = "Old", Timestamp = DateTime.Now.AddDays(-1) });
        await vm.ToggleAsync(Find(vm, "Tool"));

        vm = await f.OpenAsync();
        Assert.Equal((MenuDeskLogic.HistoryLimit, "Tool"), (vm.History.Count, vm.History[0].EntryName));
        Assert.Equal([OnFolders, OnBackground], vm.History[0].Switches);
    });
}
