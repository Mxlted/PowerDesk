using System.Collections;
using PowerDesk.Core.Permissions;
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
    private static readonly MenuSwitch OnGone = new(MenuSwitchKind.Command, "*", "Gone");
    private const string GoneFile = @"C:\Missing\gone.exe";

    private static Task RunAsync(Func<Fixture, Task> test) => WpfTest.RunAsync(async () =>
    {
        using var fixture = new Fixture();
        try { await test(fixture); }
        finally { await fixture.FinishSavesAsync(); }
    }, timeoutSeconds: 20);

    private sealed record Row(string Name, MenuEntryKind Kind, bool IsWindows, params (string Class, MenuSwitch? Switch)[] Places)
    {
        /// <summary>Uninstalled, so all that is left is PowerDesk's value.</summary>
        public bool IsLeftover { get; init; }
        /// <summary>Still registered, but this file is gone.</summary>
        public string MissingFile { get; init; } = "";
        public string? MissingDrive { get; init; }
        public bool ForEveryone { get; init; }
        public string? KeepReason { get; init; }

        public string KeyPath(string cls) => IsLeftover || Kind == MenuEntryKind.App ? ""
            : cls + (Kind == MenuEntryKind.Command ? @"\shell\" : @"\shellex\ContextMenuHandlers\") + Name;
    }

    private sealed record Prompt(string Message, string Title, string Action, string? Alternative, bool Destructive);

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
            new("Sender", MenuEntryKind.App, false, ("*", App), (".txt", App)) { KeepReason = "it belongs to an app package" },
            new("Archiver", MenuEntryKind.Extension, false, ("*", Extension)) { ForEveryone = true },
            new("Windows tool", MenuEntryKind.Command, true, ("*", Windows)) { ForEveryone = true, KeepReason = "it comes with Windows" },
            new("Fixed", MenuEntryKind.Extension, true, ("Drive", null)) { ForEveryone = true, KeepReason = "it comes with Windows" },
        ];
        public readonly List<string> Writes = [];
        public readonly HashSet<string> Deleted = [];
        /// <summary>Keys that the machine's classes hold beside one of the user's.</summary>
        public readonly HashSet<string> Shared = [];
        public readonly List<Prompt> Prompts = [];
        public readonly List<string> Incomplete = [];
        public int Scans, Notified, Restarts, Relaunches;
        public bool Confirmed = true, TakeAlternative, IsAdmin;
        public Action<MenuKeyCopy>? DuringDelete, DuringRestore;
        public Action? DuringPrompt;
        public Action? DuringScan;
        public Action? DuringRestart;
        public Func<MenuSwitch, bool>? IgnoreWrite;
        public Func<MenuSwitch, Exception?>? FailWrite;
        public Exception? FailRestart;
        public DateTime? ExplorerStarted { get; set; } = DateTime.Now.AddHours(-1);

        public Fixture()
        {
            foreach (var key in new[] { OnFolders, OnBackground, App, Extension, Windows, OnGone }) Live[key] = new(true, false, false, key.Key);
        }

        public void AddMissing(bool forEveryone = false, string file = GoneFile) =>
            Rows.Add(new("Gone", MenuEntryKind.Command, false, ("*", OnGone)) { MissingFile = file, ForEveryone = forEveryone });

        public bool Confirm(string message, string title, string action, bool destructive = false) =>
            Choose(message, title, action, null, destructive) == PromptChoice.Action;

        public PromptChoice Choose(string message, string title, string action, string? alternative, bool destructive = false)
        {
            Prompts.Add(new(message, title, action, alternative, destructive));
            DuringPrompt?.Invoke();
            return !Confirmed ? PromptChoice.Cancel : TakeAlternative && alternative is not null ? PromptChoice.Alternative : PromptChoice.Action;
        }

        public async Task<MenuDeskViewModel> OpenAsync(bool scan = true)
        {
            var permissions = new PermissionService(() => IsAdmin)
            {
                RelaunchHandler = () => { Relaunches++; return RelaunchResult.Cancelled; },
            };
            var vm = new MenuDeskViewModel(_log, _storage, Status, Recent, permissions, this, FilePath, this);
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
            var listed = new List<MenuEntry>();
            foreach (var row in Rows)
            {
                // As in Windows, what is no longer installed is only listed while PowerDesk's value is still there.
                var places = row.Places.Where(p => row.IsLeftover ? Live[p.Switch!].IsOurs : !Deleted.Contains(row.KeyPath(p.Class))).ToList();
                if (places.Count == 0) continue;
                listed.Add(new()
                {
                    Id = row.Name, Name = row.Name, Kind = row.Kind, IsWindows = row.IsWindows, Publisher = row.Name + " Inc.",
                    IsMissing = row.IsLeftover || row.MissingFile.Length > 0, MissingFile = row.MissingFile, MissingDrive = row.MissingDrive,
                    KeepReason = row.KeepReason,
                    Placements = MenuDeskLogic.Placements(places.Select(p => (MenuDeskLogic.ClassFor(p.Class), Locate(row, p.Class, p.Switch)))),
                });
            }
            return new(listed, Incomplete.ToList());
        }

        private MenuLocation Locate(Row row, string cls, MenuSwitch? key)
        {
            var (types, path) = (MenuDeskLogic.ClassFor(cls).FileTypes, row.KeyPath(cls));
            var state = key is null ? new(true, false, true, "") : Live[key];
            return new()
            {
                Switch = key, LockReason = key is null ? "Part of Explorer." : null, IsOn = state.IsOn, IsOurs = state.IsOurs, Target = state.Target,
                KeyPath = path, ForEveryone = row.ForEveryone, FileTypes = types,
            };
        }

        public MenuKeyCopy? Copy(bool forEveryone, string path) =>
            forEveryone && Shared.Contains(path) ||
            !Deleted.Contains(path) && Rows.Any(row => row.ForEveryone == forEveryone && row.Places.Any(p => row.KeyPath(p.Class) == path))
                ? new(forEveryone, path, [new("", [new("", 1, [65, 0, 0, 0])])]) : null;

        public void Delete(MenuKeyCopy copy)
        {
            DuringDelete?.Invoke(copy);
            Deleted.Add(copy.Path);
        }

        public void Restore(MenuKeyCopy copy)
        {
            DuringRestore?.Invoke(copy);
            Deleted.Remove(copy.Path);
        }

        public void Forget(MenuKeyCopy copy) { }

        public MenuSwitchState? Read(MenuSwitch target) =>
            Deleted.Contains($@"{target.Class}\shell\{target.Key}") ? null : Live.GetValueOrDefault(target);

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

        f.AddMissing();
        vm = await f.OpenAsync();
        f.DuringDelete = _ => release.Wait(TimeSpan.FromSeconds(10));
        await StopDuring(() => vm.DeleteAsync(Find(vm, "Gone")));
        vm = await f.OpenAsync();
        Assert.Equal(("Deleted", 1), (vm.History[0].Change, f.Deleted.Count));
        f.DuringRestore = _ => release.Wait(TimeSpan.FromSeconds(10));
        await StopDuring(vm.UndoLastAsync);
        Assert.Equal(("Put back", 0), ((await f.OpenAsync()).History[0].Change, f.Deleted.Count));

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
            _ = vm.DeleteAsync(Find(vm, "Tool"));
            _ = vm.RescanAsync();
        };
        await vm.ToggleAsync(Find(vm, "Archiver"));

        Assert.Equal((1, 0), (f.Prompts.Count, f.Deleted.Count));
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
        f.Rows.Add(new("Old tool", MenuEntryKind.Extension, false, ("*", old)) { IsLeftover = true });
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

    // ------------------------------------------------------------------ deleting

    [Fact]
    public Task Delete_MissingEntry_WarnsFirstAndCanBeUndoneAfterARestart() => RunAsync(async f =>
    {
        f.AddMissing();
        var vm = await f.OpenAsync();
        vm.SelectedEntry = Find(vm, "Gone");
        f.Confirmed = false;
        await vm.DeleteAsync(vm.SelectedEntry);

        Assert.Equal((0, 0, false), (f.Deleted.Count, vm.History.Count, vm.IsBusy));
        var prompt = Assert.Single(f.Prompts);
        Assert.Equal(new("Delete 'Gone'?\n\nThe file behind this entry could not be found:\n" + GoneFile +
            "\n\nPowerDesk keeps a copy, so you can put it back from History.", "Delete entry", "Delete", null, true), prompt);

        f.Confirmed = true;
        await vm.DeleteAsync(vm.SelectedEntry);
        Assert.Equal([@"*\shell\Gone"], f.Deleted);
        Assert.Equal((StatusKind.Success, "Deleted: Gone."), (f.Status.Kind, f.Status.Message));
        Assert.Equal((1, null), (f.Notified, vm.SelectedEntry));
        Assert.DoesNotContain(vm.Entries, e => e.Name == "Gone");

        vm = await f.OpenAsync();
        Assert.Equal("Deleted", vm.History.Single().Change);
        await vm.UndoLastAsync();

        Assert.True(Find(vm, "Gone").IsMissing);
        Assert.Equal((2, "Put back: Gone."), (f.Prompts.Count, f.Status.Message));
        Assert.Equal(["Put back", "Deleted"], vm.History.Select(h => h.Change));
        Assert.False(vm.UndoLastCommand.CanExecute(null));
        Assert.False((await f.OpenAsync()).UndoLastCommand.CanExecute(null));
    });

    [Fact]
    public Task Delete_WorkingEntry_NeedsTheOptionAndSuggestsTurningItOff() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        Assert.False(vm.AllowDeletingWorking);
        await vm.DeleteAsync(Find(vm, "Tool"));
        var prompt = Assert.Single(f.Prompts);
        Assert.Equal(("Turn off instead?", "Turn off", false), (prompt.Title, prompt.Action, prompt.Destructive));
        Assert.StartsWith("PowerDesk does not delete 'Tool' because it still works.", prompt.Message);
        Assert.Contains("first select \"Allow deleting entries that still work\"", prompt.Message);
        Assert.Equal(("Off", "Turned off: Tool."), (Find(vm, "Tool").StatusLabel, f.Status.Message));

        await vm.DeleteAsync(Find(vm, "Tool")); // It is off by now, so there is nothing to suggest.
        Assert.Equal((1, StatusKind.Warning), (f.Prompts.Count, f.Status.Kind));
        Assert.Contains("first select \"Allow deleting entries that still work\"", f.Status.Message);

        vm.AllowDeletingWorking = true;
        vm = await f.OpenAsync();
        Assert.True(vm.AllowDeletingWorking);
        await vm.ToggleAsync(Find(vm, "Tool"));
        f.TakeAlternative = true;
        await vm.DeleteAsync(Find(vm, "Tool"));
        prompt = f.Prompts[^1];
        Assert.Equal(("Delete entry", "Delete", "Turn off instead", true), (prompt.Title, prompt.Action, prompt.Alternative, prompt.Destructive));
        Assert.Contains("This entry still works. Turning it off hides it too", prompt.Message);
        Assert.Equal((2, "Off", 0), (f.Prompts.Count, Find(vm, "Tool").StatusLabel, f.Deleted.Count));

        await vm.DeleteAsync(Find(vm, "Tool"));
        Assert.Equal((null, true), (f.Prompts[^1].Alternative, f.Prompts[^1].Message.Contains("It is off already, so your menus do not show it.")));
        Assert.Equal([@"Directory\shell\Tool", @"Directory\Background\shell\Tool"], f.Deleted);
        await vm.UndoLastAsync();
        Assert.Equal("Off", Find(vm, "Tool").StatusLabel);
    });

    [Theory]
    [InlineData("Sender", "it belongs to an app package", true)]
    [InlineData("Windows tool", "it comes with Windows", true)]
    [InlineData("Fixed", "it comes with Windows", false)]
    public Task Delete_KeepsWhatWindowsAndAppPackagesAdd(string name, string reason, bool canTurnOff) => RunAsync(async f =>
    {
        f.IsAdmin = true;
        var vm = await f.OpenAsync();
        (vm.AllowDeletingWorking, vm.ShowWindowsEntries) = (true, true);
        await vm.DeleteAsync(Find(vm, name));

        Assert.Equal((canTurnOff ? 1 : 0, 0), (f.Prompts.Count, f.Deleted.Count));
        var text = canTurnOff ? f.Prompts[0].Message : f.Status.Message;
        Assert.StartsWith($"PowerDesk does not delete '{name}' because {reason}.", text);
        Assert.DoesNotContain("Allow deleting", text); // It would not help here.
        Assert.Equal(!canTurnOff, Find(vm, name).IsOn);
    });

    [Fact]
    public Task Delete_ForEveryone_NeedsAdministratorAccess() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        vm.AllowDeletingWorking = true;
        await vm.DeleteAsync(Find(vm, "Archiver"));
        var prompt = Assert.Single(f.Prompts);
        Assert.Equal(("Administrator access needed", "Relaunch as administrator", "Turn off instead", false),
            (prompt.Title, prompt.Action, prompt.Alternative, prompt.Destructive));
        Assert.StartsWith("Deleting 'Archiver' needs administrator access, because it is registered for every user of this PC.", prompt.Message);
        Assert.Equal((1, 0, 0, false, "Elevation cancelled."), (f.Relaunches, f.Deleted.Count, vm.History.Count, vm.IsBusy, f.Status.Message));

        // Turning it off needs no access, but stops the whole extension, which is still worth a question.
        f.TakeAlternative = true;
        await vm.DeleteAsync(Find(vm, "Archiver"));
        Assert.Equal((3, "Turn off extension"), (f.Prompts.Count, f.Prompts[^1].Title));
        Assert.Equal((1, "Off"), (f.Relaunches, Find(vm, "Archiver").StatusLabel));

        f.IsAdmin = true;
        vm = await f.OpenAsync();
        await vm.DeleteAsync(Find(vm, "Archiver"));
        Assert.StartsWith("Delete 'Archiver' for every user of this PC?\n\n", f.Prompts[^1].Message);
        Assert.Equal([@"*\shellex\ContextMenuHandlers\Archiver"], f.Deleted);

        f.IsAdmin = false;
        vm = await f.OpenAsync();
        f.Confirmed = false;
        await vm.UndoLastAsync();
        Assert.Equal((5, "Administrator access needed", 1), (f.Prompts.Count, f.Prompts[^1].Title, f.Relaunches));
        Assert.StartsWith("Putting back 'Archiver' needs administrator access, because it was deleted for every user of this PC.", f.Prompts[^1].Message);
        f.Confirmed = true;
        await vm.UndoLastAsync();
        Assert.Equal((2, 1), (f.Relaunches, f.Deleted.Count));

        f.IsAdmin = true;
        vm = await f.OpenAsync();
        await vm.UndoLastAsync();
        Assert.Equal(("Off", 0), (Find(vm, "Archiver").StatusLabel, f.Deleted.Count));
    });

    [Fact]
    public Task Delete_Bulk_LeavesOutWhatHasToStay() => RunAsync(async f =>
    {
        f.AddMissing();
        var vm = await f.OpenAsync();
        vm.ShowWindowsEntries = true;
        await vm.DeleteAsync((IList?)null);
        Assert.Equal((0, "Select one or more entries first."), (f.Prompts.Count, f.Status.Message));

        f.Confirmed = false;
        await vm.DeleteAsync(vm.Entries.Where(e => e.Name != "Gone").ToList());
        Assert.Equal("Turn off instead?", f.Prompts[^1].Title);
        Assert.Contains("\n  • Tool: it still works\n  • Sender: it belongs to an app package\n", f.Prompts[^1].Message);
        Assert.Contains("To delete those that still work anyway, first select", f.Prompts[^1].Message);

        await vm.DeleteAsync(vm.Entries.ToList());
        Assert.StartsWith("Delete 'Gone'?", f.Prompts[^1].Message);
        Assert.Contains("These stay:\n  • Tool: it still works", f.Prompts[^1].Message);
        Assert.Null(f.Prompts[^1].Alternative);

        vm.AllowDeletingWorking = true;
        await vm.DeleteAsync(vm.Entries.ToList());
        Assert.StartsWith("Delete 2 entries?\n\nTurning them off instead hides them too, and you can turn them back on at any time.\n\n", f.Prompts[^1].Message);
        Assert.Contains("\n\n  • Tool (still works)\n  • Gone (missing)\n\nThese stay:\n", f.Prompts[^1].Message);
        Assert.Contains("\n  • Archiver: it needs administrator access", f.Prompts[^1].Message);
        Assert.Equal((0, 0), (f.Writes.Count, f.Deleted.Count));

        (f.Confirmed, f.IsAdmin) = (true, true);
        vm = await f.OpenAsync();
        await vm.DeleteAsync(vm.Entries.ToList());
        Assert.StartsWith("Delete 3 entries?", f.Prompts[^1].Message);
        Assert.Contains("  • Tool (still works)\n  • Archiver (still works, deleted for every user)\n  • Gone (missing)\n", f.Prompts[^1].Message);
        Assert.Equal((4, 1, "Tool, Archiver, Gone"), (f.Deleted.Count, vm.History.Count, vm.History[0].EntryName));
        Assert.Equal(["Sender", "Windows tool", "Fixed"], vm.Entries.Select(e => e.Name));

        (f.IsAdmin, f.Confirmed) = (false, false);
        vm = await f.OpenAsync();
        await vm.UndoLastAsync();
        Assert.Contains("because part of it was deleted for every user of this PC.", f.Prompts[^1].Message);
        (f.IsAdmin, f.Confirmed) = (true, true);
        vm = await f.OpenAsync();
        await vm.UndoLastAsync();
        Assert.Equal((0, 6), (f.Deleted.Count, vm.Entries.Count));
    });

    [Fact]
    public Task Delete_Bulk_NamesEveryEntryThatGoes() => RunAsync(async f =>
    {
        var names = Enumerable.Range(1, 30).Select(i => $"Old {i:00}").ToList();
        foreach (var name in names) f.Rows.Add(new(name, MenuEntryKind.Command, false, ("*", null)) { MissingFile = GoneFile, ForEveryone = true });
        f.IsAdmin = true;
        var vm = await f.OpenAsync();
        await vm.ToggleAsync(Find(vm, "Archiver"));
        f.Confirmed = false;

        await vm.DeleteAsync(vm.Entries.Where(e => e.IsMissing).ToList());
        var prompt = f.Prompts[^1];
        Assert.Equal((null, "Delete 30 entries for every user of this PC?\n\nPowerDesk keeps a copy, so you can put them back from History.\n\n" +
            string.Join("\n", names.Select(name => $"  • {name} (missing)"))), (prompt.Alternative, prompt.Message));

        vm.AllowDeletingWorking = true;
        await vm.DeleteAsync(vm.Entries.Where(e => e.ForEveryone && e.KeepReason is null).ToList());
        Assert.Contains("If you delete them, their apps may add them again when they update.", f.Prompts[^1].Message);
        Assert.Contains("Deleting an extension that PowerDesk blocks also unblocks its other parts, such as icons or property pages.", f.Prompts[^1].Message);
        Assert.Empty(f.Deleted);
    });

    [Fact]
    public Task Delete_SavesItsCopyBeforeAnythingGoes() => RunAsync(async f =>
    {
        f.AddMissing();
        var vm = await f.OpenAsync();
        var begun = new TaskCompletionSource();
        using var release = new ManualResetEventSlim();
        var copy = "";
        f.DuringDelete = _ => { copy = File.ReadAllText(f.FilePath); begun.SetResult(); release.Wait(TimeSpan.FromSeconds(10)); };
        var work = vm.DeleteAsync(Find(vm, "Gone"));
        await begun.Task;
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize(@"*\shell\Gone"), copy);
        vm.ShowWindowsEntries = true; // This saves as well and must not drop the copy.
        await f.FinishSavesAsync();
        var saved = File.ReadAllText(f.FilePath);
        release.Set();
        await work;
        await f.FinishSavesAsync();

        File.WriteAllText(f.FilePath, saved); // As if PowerDesk had stopped right there.
        vm = await f.OpenAsync();
        Assert.Equal(("Deleted", true), (vm.History.Single().Change, vm.ShowWindowsEntries));
        await vm.UndoLastAsync();
        Assert.True(Find(vm, "Gone").IsMissing);
    });

    [Theory]
    [InlineData("{}", 1)]
    [InlineData("{ broken", 0)] // PowerDesk never saves over a file that it cannot read.
    public Task Delete_StopsWhenItsCopyCannotBeSaved(string settings, int deletedLater) => RunAsync(async f =>
    {
        f.AddMissing();
        File.WriteAllText(f.FilePath, settings);
        var vm = await f.OpenAsync();
        using (new FileStream(f.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            await vm.DeleteAsync(Find(vm, "Gone"));

        Assert.Equal((0, 0), (f.Deleted.Count, vm.History.Count));
        Assert.Equal((StatusKind.Warning, "Could not save a copy for undo, so nothing was deleted."), (f.Status.Kind, f.Status.Message));

        await vm.DeleteAsync(Find(vm, "Gone"));
        Assert.Equal((deletedLater, deletedLater), (f.Deleted.Count, vm.History.Count));
    });

    [Fact]
    public Task Delete_ReportsWhatWindowsRefuses() => RunAsync(async f =>
    {
        f.AddMissing();
        var vm = await f.OpenAsync();
        vm.AllowDeletingWorking = true;
        f.DuringDelete = _ => throw new UnauthorizedAccessException("Secret detail");
        await vm.DeleteAsync(Find(vm, "Gone"));
        Assert.Equal((MenuController.Kept, StatusKind.Warning, 0), (f.Status.Message, f.Status.Kind, vm.History.Count));
        Assert.True(Find(vm, "Gone").IsMissing);
        Assert.Empty((await f.OpenAsync()).History); // The copy that was saved first is gone again as well.

        f.DuringDelete = key => { if (key.Path.Contains("Background")) throw new InvalidOperationException("Busy"); };
        await vm.DeleteAsync(vm.Entries.Where(e => e.Name is "Gone" or "Tool").ToList());
        Assert.Equal("Only part of this changed. Tool: Busy", f.Status.Message);
        Assert.Equal(("Gone", 1, 2), (vm.History.Single().EntryName, f.Deleted.Count, Find(vm, "Tool").Placements.Count));

        f.DuringRestore = _ => throw new IOException("Unavailable");
        await vm.DeleteAsync(Find(vm, "Tool"));
        Assert.Equal($"Only part of this changed. {MenuController.Broken}", f.Status.Message);
        Assert.Equal(("Tool", 1), (vm.History[0].EntryName, Find(vm, "Tool").Placements.Count));

        f.DuringRestore = _ => throw new UnauthorizedAccessException("Secret detail");
        await vm.UndoLastAsync();
        Assert.Equal(("Windows did not allow all of it to be put back. It is still in History, so you can try again.", StatusKind.Warning),
            (f.Status.Message, f.Status.Kind));
        (f.DuringDelete, f.DuringRestore) = (null, null);
        await vm.UndoLastAsync();
        Assert.Equal(("Put back: Tool.", 2), (f.Status.Message, Find(vm, "Tool").Placements.Count));

        f.DuringScan = () => throw new IOException("Unavailable");
        await vm.DeleteAsync(Find(vm, "Tool"));
        Assert.Equal(("Could not check what is there now, so nothing was deleted.", 1), (f.Status.Message, f.Deleted.Count));
    });

    [Fact]
    public Task Delete_TakesItsBlockAndTheRestartNoticeAlong() => RunAsync(async f =>
    {
        f.IsAdmin = true;
        var vm = await f.OpenAsync();
        vm.AllowDeletingWorking = true;
        await vm.ToggleAsync(Find(vm, "Archiver"));
        Assert.NotNull(vm.RestartNotice);

        await vm.DeleteAsync(Find(vm, "Archiver"));
        Assert.Contains("also unblocks its other parts", f.Prompts[^1].Message);
        Assert.Equal((null, "Deleted: Archiver.", true), (vm.RestartNotice, f.Status.Message, f.Live[Extension].IsOn));
        vm = await f.OpenAsync();
        Assert.Null(vm.RestartNotice);

        await vm.UndoLastAsync();
        Assert.Equal(("Off", true), (Find(vm, "Archiver").StatusLabel, Find(vm, "Archiver").IsOurs));
        Assert.Contains("1 change", vm.RestartNotice);
        Assert.Equal("Put back: Archiver. Restart File Explorer to see it.", f.Status.Message);
    });

    [Fact]
    public Task Delete_NeedsTheOptionWhileTheDriveOfAFileIsAway() => RunAsync(async f =>
    {
        f.Rows.Add(new("On a stick", MenuEntryKind.Command, false, ("*", OnGone)) { MissingDrive = "Q:" });
        f.Rows.Add(new("Old tool", MenuEntryKind.Extension, false, ("*", App)) { IsLeftover = true });
        f.Live[App] = new(false, true, false, "");
        var vm = await f.OpenAsync();
        f.Confirmed = false;

        await vm.DeleteAsync(Find(vm, "On a stick"));
        Assert.Equal("Turn off", f.Prompts[^1].Action);
        Assert.StartsWith("PowerDesk does not delete 'On a stick' because its file may still be on drive Q:, which is not available right now.\n\n" +
            "You can turn it off instead.", f.Prompts[^1].Message);

        vm.AllowDeletingWorking = true;
        await vm.DeleteAsync(Find(vm, "On a stick"));
        Assert.Equal("Turn off instead", f.Prompts[^1].Alternative);
        Assert.StartsWith("Delete 'On a stick'?\n\nThe file behind this entry is on drive Q:, which is not available right now. " +
            "The entry can work again once the drive is back. Turning it off hides it too", f.Prompts[^1].Message);
        Assert.DoesNotContain("administrator", f.Prompts[^1].Message);

        f.IsAdmin = true; // Which can be why the drive is away.
        vm = await f.OpenAsync();
        await vm.DeleteAsync(Find(vm, "On a stick"));
        Assert.Contains("PowerDesk runs as administrator now, which often hides network drives.", f.Prompts[^1].Message);
        await vm.DeleteAsync(vm.Entries.Where(e => e.Name is "On a stick" or "Old tool").ToList());
        Assert.Contains("PowerDesk runs as administrator now, which often hides network drives.", f.Prompts[^1].Message);
        Assert.EndsWith("\n\n  • On a stick (drive Q: is not available)\n  • Old tool (missing)", f.Prompts[^1].Message);

        await vm.DeleteAsync(Find(vm, "Old tool"));
        Assert.Equal("Delete 'Old tool'?\n\nWhat this entry runs is no longer installed.\n\nPowerDesk keeps a copy, so you can put it back from History.",
            f.Prompts[^1].Message);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PutBack_SaysWhatTheAppAddedAgainItself(bool all) => RunAsync(async f =>
    {
        const string gone = @"*\shell\Gone";
        f.AddMissing();
        var vm = await f.OpenAsync();
        vm.AllowDeletingWorking = true;
        await vm.DeleteAsync(vm.Entries.Where(e => e.Name == "Gone" || !all && e.Name == "Tool").ToList());
        f.Shared.Add(gone); // Installed for every user since.
        vm = await f.OpenAsync();
        await vm.UndoLastAsync();

        Assert.Equal(all ? "Nothing was put back, because the app has added it again itself." : "Put back: Tool, Gone. The app has added the rest again itself.",
            f.Status.Message);
        Assert.Equal([gone], f.Deleted);
        Assert.Equal((all ? 1 : 2, false), (vm.History.Count, vm.UndoLastCommand.CanExecute(null))); // Undo has nothing left to do.
    });

    [Fact]
    public Task Undo_MovesPastACopyThatCannotBeVerified() => RunAsync(async f =>
    {
        f.AddMissing(forEveryone: true);
        f.IsAdmin = true;
        var vm = await f.OpenAsync();
        vm.AllowDeletingWorking = true;
        await vm.ToggleAsync(Find(vm, "Tool"));
        await vm.DeleteAsync(vm.Entries.Where(e => e.Name is "Gone" or "Archiver").ToList());

        // One of the two can still come back, so this stays the change to undo.
        static bool IsAltered(MenuKeyCopy copy) => copy.Path.EndsWith("Archiver");
        f.DuringRestore = copy => throw (IsAltered(copy) ? new InvalidOperationException(MenuController.Altered) : new UnauthorizedAccessException());
        await vm.UndoLastAsync();
        Assert.Contains("so you can try again", f.Status.Message);
        f.DuringRestore = copy => { if (IsAltered(copy)) throw new InvalidOperationException(MenuController.Altered); };
        await vm.UndoLastAsync();
        Assert.Equal(($"Only part of this changed. {MenuController.Altered}", StatusKind.Warning), (f.Status.Message, f.Status.Kind));
        Assert.Equal([@"*\shellex\ContextMenuHandlers\Archiver"], f.Deleted);

        vm = await f.OpenAsync();
        await vm.UndoLastAsync();
        Assert.Equal(("Turned on: Tool.", false), (f.Status.Message, vm.UndoLastCommand.CanExecute(null)));
    });

    [Fact]
    public Task PutBack_RemembersThatTheUsersCommandReplacedAnother() => RunAsync(async f =>
    {
        f.AddMissing();
        f.Shared.Add(@"*\shell\Gone");
        var vm = await f.OpenAsync();
        await vm.DeleteAsync(Find(vm, "Gone"));
        vm = await f.OpenAsync();
        await vm.UndoLastAsync();
        Assert.Equal(("Put back: Gone.", 0), (f.Status.Message, f.Deleted.Count));
    });

    [Fact]
    public Task PutBack_RestoresAnOlderDeletionAndNothingElse() => RunAsync(async f =>
    {
        f.AddMissing();
        var vm = await f.OpenAsync();
        await vm.DeleteAsync(Find(vm, "Gone"));
        await vm.ToggleAsync(Find(vm, "Tool"));
        await vm.PutBackAsync(); // Nothing is selected.
        Assert.Single(f.Deleted);
        vm.SelectedChange = vm.History[0];
        Assert.False(vm.PutBackCommand.CanExecute(null)); // This one was not a deletion.
        vm.SelectedChange = vm.History[1];
        Assert.True(vm.PutBackCommand.CanExecute(null));

        f.Confirmed = false;
        await vm.RestoreAllAsync();
        Assert.Contains("Deleted entries stay deleted.", f.Prompts[^1].Message);
        await vm.PutBackCommand.ExecuteAsync(null);
        Assert.Equal((true, "Off"), (Find(vm, "Gone").IsMissing, Find(vm, "Tool").StatusLabel));
        Assert.False(vm.PutBackCommand.CanExecute(null));
        await vm.RestoreAllAsync();
        Assert.DoesNotContain("Deleted entries", f.Prompts[^1].Message);

        await vm.UndoLastAsync();
        Assert.Equal("On", Find(vm, "Tool").StatusLabel);
        Assert.False(vm.UndoLastCommand.CanExecute(null));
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
    [InlineData("""{ "history": [ { "isDeletion": true, "keys": [ null ] } ] }""")]
    [InlineData("""{ "history": [ { "isDeletion": true, "keys": [ { "path": "*\\shell\\Tool" } ] } ] }""")]
    [InlineData("""{ "history": [ { "isDeletion": true, "keys": [ { "path": "*\\shell", "keys": [] } ] } ] }""")]
    [InlineData("""{ "history": [ { "isDeletion": true, "keys": [ { "path": "*\\shell\\Tool", "keys": [ { "path": "" } ] } ] } ] }""")]
    [InlineData("""{ "history": [ { "isDeletion": true, "keys": [ { "path": "*\\shell\\Tool", "keys": [ { "path": "", "values": [ { "name": "" } ] } ] } ] } ] }""")]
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
    public Task SettingsFromBeforeDeleting_StillLoad() => RunAsync(async f =>
    {
        File.WriteAllText(f.FilePath, """
            {
              "showWindowsEntries": true,
              "history": [ { "timestamp": "2026-12-01T10:00:00+01:00", "entryName": "Tool", "turnedOn": false, "isUndo": false, "undone": false,
                             "switches": [ { "kind": 0, "class": "Directory", "key": "Tool", "original": null } ] } ],
              "awaitingRestart": {}, "awaitingRestartSince": null
            }
            """);
        f.Live[OnFolders] = f.Live[OnFolders] with { IsOn = false, IsOurs = true };
        var vm = await f.OpenAsync();

        Assert.Equal((true, false, "Off"), (vm.ShowWindowsEntries, vm.AllowDeletingWorking, vm.History.Single().Change));
        await vm.UndoLastAsync();
        Assert.True(f.Live[OnFolders].IsOn);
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
