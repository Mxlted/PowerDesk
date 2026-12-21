using System.Text;
using System.Windows.Threading;
using Microsoft.Win32;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Models;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.StartupPilot.Models;
using PowerDesk.Modules.StartupPilot.Services;
using PowerDesk.Modules.StartupPilot.ViewModels;

namespace PowerDesk.Tests.Modules;

public sealed class StartupPilotWorkflowTests
{
    private static StartupItem Entry(string name = "Vendor", bool enabled = true, string command = "app.exe",
        string? locator = null, bool admin = false) => new()
    {
        Name = name, Source = StartupSource.Registry, Scope = admin ? "HKLM" : "HKCU",
        Locator = locator ?? name, Enabled = enabled, CommandLine = command, RequiresAdmin = admin,
    };

    private static StartupItem Service(ServiceStartupType mode = ServiceStartupType.Manual) => new()
    {
        Name = "Test service", Source = StartupSource.Service, Scope = "Service", Locator = "TestSvc",
        ServiceStartupType = mode, Enabled = mode == ServiceStartupType.Automatic, RequiresAdmin = true,
    };

    // The VM owns WPF collection views. Keep continuations on the same dispatcher as those views.
    private static Task RunAsync(Func<Fixture, Task> test)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(new Action(async () =>
            {
                try
                {
                    using (var fixture = new Fixture()) await test(fixture);
                    done.SetResult();
                }
                catch (Exception ex) { done.SetException(ex); }
                finally { dispatcher.InvokeShutdown(); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class Fixture : IDisposable, ILogger, IConfirmationService, IStartupSystem
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("PowerDeskTests-").FullName;
        public string FilePath => Path.Combine(_dir, "settings.json");
        public string CsvPath => Path.Combine(_dir, "history.csv");
        public string LogFilePath => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
        public void Dispose() => Directory.Delete(_dir, recursive: true);

        public readonly StatusService Status = new();
        public readonly RecentActionsService Recent = new();
        public readonly List<StartupItem> Live = [];
        public readonly List<bool> Scans = [];
        public readonly List<string> Writes = [];
        public readonly List<string> Prompts = [];
        public readonly AppSettings Shell = new();
        public int RegistrationSaves;
        public bool Admin;
        public bool Confirmed = true;
        public bool IgnoreWrite;
        public bool FailRead;
        public int Reads;
        public Action? DuringPrompt;
        public Func<Task<StartupScanResult>>? Scan;
        public Func<StartupItem, StartupActionResult>? Write;
        public Func<string, StartupActionResult>? Add;
        public Func<bool>? ReadRegistration;
        public Func<Task<bool>> SaveRegistration = () => Task.FromResult(true);

        public bool Confirm(string message, string title, bool destructive = false)
        {
            Prompts.Add(title);
            DuringPrompt?.Invoke();
            return Confirmed;
        }

        public async Task<StartupPilotViewModel> OpenAsync()
        {
            var vm = new StartupPilotViewModel(this, new JsonStorageService(this), Status, Recent,
                new PermissionService(), this, FilePath, Admin, showMicrosoft =>
                {
                    Scans.Add(showMicrosoft);
                    return Scan?.Invoke() ?? Task.FromResult(Snapshot());
                }, this, () => StartupRegistration.RefreshPreferenceAsync(Shell,
                    ReadRegistration ?? (() => Live.Any(i => StartupPilotLogic.IsPowerDeskRegistration(i) && i.Enabled)),
                    () => { RegistrationSaves++; return SaveRegistration(); }));
            await vm.InitializeAsync();
            return vm;
        }

        // Windows state, snapshots and the displayed rows must never share mutable instances.
        private static StartupItem Copy(StartupItem item) => new()
        {
            Name = item.Name, Source = item.Source, Scope = item.Scope, Locator = item.Locator,
            Enabled = item.Enabled, ServiceStartupType = item.ServiceStartupType, RequiresAdmin = item.RequiresAdmin,
            CommandLine = item.CommandLine, TargetPath = item.TargetPath, SourceVersion = item.SourceVersion,
        };

        public StartupScanResult Snapshot()
        {
            var scan = new StartupScanResult(this);
            scan.Items.AddRange(Live.Select(Copy));
            return scan;
        }

        public StartupItem? ReadCurrent(StartupItem item, string locator)
        {
            Reads++;
            if (FailRead) throw new IOException("Read unavailable");
            var live = Live.SingleOrDefault(i => i.Locator == locator && i.Source == item.Source);
            return live is null ? null : Copy(live);
        }

        private StartupActionResult Apply(StartupItem item, bool enabled, ServiceStartupType mode)
        {
            Writes.Add(item.Locator);
            var result = Write?.Invoke(item) ?? new StartupActionResult { Success = true, Message = "Changed." };
            if (result.Success && !IgnoreWrite)
            {
                var live = Live.Single(i => i.Locator == item.Locator && i.Source == item.Source);
                live.Locator = result.UpdatedLocator ?? live.Locator;
                live.Enabled = enabled;
                live.ServiceStartupType = mode;
            }
            return result;
        }

        public StartupActionResult Toggle(StartupItem item, bool enable) =>
            Apply(item, enable, ServiceStartupType.Unknown);

        public StartupActionResult SetServiceStartupType(StartupItem item, ServiceStartupType mode) =>
            Apply(item, mode == ServiceStartupType.Automatic, mode);

        public StartupActionResult AddStartupFolderEntry(string targetPath, bool allUsers) =>
            Add?.Invoke(targetPath) ?? throw new InvalidOperationException("Unexpected addition.");
    }

    [Fact]
    public Task Shutdown_DiscardsPendingScanWithoutSavingOrSyncingLateResults() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        var previous = File.ReadAllBytes(f.FilePath);
        f.Live.Add(Entry());
        var pending = new TaskCompletionSource<StartupScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        f.ReadRegistration = () => { reads++; return true; };
        f.Scan = () => pending.Task;
        var scan = vm.RescanAsync();
        await vm.RescanAsync();
        await vm.ShutdownAsync(persist: false);
        pending.SetResult(f.Snapshot());
        await scan;
        await vm.RescanAsync();
        Assert.False(vm.IsScanning);
        Assert.Empty(vm.Items);
        Assert.Equal(0, reads);
        Assert.Equal(previous, File.ReadAllBytes(f.FilePath));
    });

    [Fact]
    public Task PartialScan_KeepsResultsNotesAndLastFullTime_UntilCleanEmptyScan() => RunAsync(async f =>
    {
        f.Live.AddRange([Entry(), Service()]);
        var vm = await f.OpenAsync();
        var previous = vm.LastScan;
        Assert.NotNull(previous);
        vm.SelectedItem = vm.Items[0];
        vm.SelectedService = vm.Items[1];
        await vm.TogglePinnedAsync(vm.SelectedItem);
        await vm.SetNoteAsync(vm.SelectedItem, "Keep");
        await vm.SetNoteAsync(vm.SelectedService, "Service note");

        f.Scan = () =>
        {
            var scan = f.Snapshot();
            scan.SafeAdd(StartupSource.TaskScheduler, () => throw new UnauthorizedAccessException());
            scan.TryRead(StartupSource.Registry, () => throw new IOException());
            return Task.FromResult(scan);
        };
        await vm.RescanAsync();
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Contains("Task Scheduler", vm.ScanWarning);
        Assert.Contains("Registry", vm.ScanWarning);
        Assert.Equal(vm.ScanWarning, f.Recent.Items[0].Description);
        Assert.Equal(previous, vm.LastScan);
        Assert.Equal(1, vm.StartupEntryCount);
        Assert.Equal(1, vm.ServiceCount);
        Assert.Same(vm.SelectedItem, Assert.Single(vm.ItemsView.Cast<StartupItem>()));
        Assert.Same(vm.SelectedService, Assert.Single(vm.ServicesView.Cast<StartupItem>()));
        Assert.True(vm.SelectedItem!.IsPinned);
        Assert.Equal("Keep", vm.SelectedItem.Note);
        Assert.Equal("Service note", vm.SelectedService!.Note);
        Assert.True(vm.SelectedService.NeedsElevation);

        f.Live.Clear();
        await vm.RescanAsync();
        Assert.Empty(vm.Items);
        Assert.NotNull(vm.ScanWarning);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        f.Scan = null;
        await vm.RescanAsync();
        Assert.Empty(vm.Items);
        Assert.Null(vm.ScanWarning);
        Assert.Equal(StatusKind.Success, f.Status.Kind);
        Assert.Null(vm.SelectedItem);
        Assert.Null(vm.SelectedService);
        Assert.Single(vm.Settings.Pinned);
        Assert.Equal(2, vm.Settings.Notes.Count);
    });

    [Fact]
    public Task VisibleRows_RespectPinOrderSearchAndVerifiedStateChanges() => RunAsync(async f =>
    {
        f.Live.AddRange([Entry("Alpha"), Entry("Zulu"), Service()]);
        var vm = await f.OpenAsync();
        await vm.TogglePinnedAsync(vm.Items[1]);
        await vm.RescanAsync();
        Assert.Equal(["Zulu", "Alpha"], vm.ItemsView.Cast<StartupItem>().Select(i => i.Name));
        vm.SearchText = "TestSvc";
        Assert.True(vm.ItemsView.IsEmpty);
        Assert.Single(vm.ServicesView.Cast<StartupItem>());
        vm.SearchText = "";
        vm.StatusFilter = StartupStatusFilter.Enabled;
        await vm.ToggleItemAsync(vm.Items[1]);
        Assert.Equal("Alpha", Assert.Single(vm.ItemsView.Cast<StartupItem>()).Name);
        await vm.UndoLastAsync();
        Assert.True(vm.ItemsView.Cast<StartupItem>().First().IsPinned);
        Assert.Single(vm.ServicesView.Cast<StartupItem>());
    });

    [Fact]
    public Task FailedScan_ReportsPreviousRowsWithoutChangingLastFullTime() => RunAsync(async f =>
    {
        f.Live.Add(Entry());
        var vm = await f.OpenAsync();
        var last = vm.LastScan;
        var row = Assert.Single(vm.Items);
        f.Scan = () => throw new IOException();
        await vm.RescanAsync();
        Assert.Equal(StatusKind.Error, f.Status.Kind);
        Assert.Contains("previous", vm.ScanWarning);
        Assert.Same(row, Assert.Single(vm.Items));
        Assert.Equal(last, vm.LastScan);
        Assert.False(vm.IsBusy);
    });

    [Theory]
    [InlineData("removed")]
    [InlineData("replaced")]
    [InlineData("disabled")]
    [InlineData("unreadable")]
    public Task Toggle_RechecksAfterConfirmation_RejectsStaleRows(string reason) => RunAsync(async f =>
    {
        f.Live.Add(Entry());
        var vm = await f.OpenAsync();
        f.DuringPrompt = () =>
        {
            switch (reason)
            {
                case "removed": f.Live.Clear(); break;
                case "replaced": f.Live[0] = Entry(command: "app.exe --different"); break;
                case "disabled": f.Live[0].Enabled = false; break;
                case "unreadable": f.FailRead = true; break;
            }
        };
        await vm.ToggleItemAsync(vm.Items[0]);
        Assert.Empty(f.Writes);
        Assert.True(vm.Items[0].Enabled);
        Assert.Empty(vm.History);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Contains("Rescan", f.Status.Message);
        Assert.False(vm.IsBusy);
    });

    [Fact]
    public Task ChangedStartupFileVersion_IsNotTheSameTarget() => RunAsync(async f =>
    {
        static StartupItem FileItem(string stamp) => new()
        {
            Source = StartupSource.StartupFolder, Name = "App", Locator = @"C:\Startup\App.url",
            SourceVersion = stamp, Enabled = false,
        };
        f.Live.Add(FileItem("before"));
        var vm = await f.OpenAsync();
        f.Live[0] = FileItem("after");
        await vm.ToggleItemAsync(vm.Items[0]);
        Assert.Empty(f.Writes);
        Assert.Empty(vm.History);
    });

    [Theory]
    [InlineData("cancel", StatusKind.Info)]
    [InlineData("denied", StatusKind.Warning)]
    [InlineData("exception", StatusKind.Error)]
    [InlineData("no effect", StatusKind.Warning)]
    [InlineData("unverified", StatusKind.Warning)]
    public Task FailedChange_DoesNotClaimSuccessOrWriteHistory(string reason, StatusKind expected) => RunAsync(async f =>
    {
        f.Live.Add(Entry());
        var vm = await f.OpenAsync();
        f.Status.Set("Ready");
        f.Confirmed = reason != "cancel";
        f.IgnoreWrite = reason == "no effect";
        f.Write = _ =>
        {
            if (reason == "exception") throw new IOException("Failed");
            if (reason == "denied") return new() { NeedsElevation = true, Message = "Denied" };
            if (reason == "unverified") f.FailRead = true;
            return new() { Success = true };
        };
        await vm.ToggleItemAsync(vm.Items[0]);
        Assert.Equal(reason == "cancel" ? 0 : 1, f.Writes.Count);
        Assert.Equal(reason switch { "cancel" => 0, "no effect" or "unverified" => 2, _ => 1 }, f.Reads);
        Assert.True(vm.Items[0].Enabled);
        Assert.Empty(vm.History);
        Assert.Single(f.Recent.Items); // only the launch scan
        Assert.Equal(expected, f.Status.Kind);
        Assert.False(vm.IsBusy);
    });

    [Fact]
    public Task Bulk_RecordsOnlyVerifiedChangesAndSkipsServicesAndAdmin() => RunAsync(async f =>
    {
        f.Live.AddRange([Entry(), Entry("Denied"), Entry("Failed"), Entry("Changed"), Entry("Admin", admin: true),
            Entry("Off", false), Service()]);
        var vm = await f.OpenAsync();
        f.Live[3].Enabled = false;
        f.Write = i => i.Name switch
        {
            "Denied" => new() { NeedsElevation = true },
            "Failed" => new() { Message = "Unavailable" },
            _ => new() { Success = true },
        };
        await vm.BulkDisableAsync(vm.Items.Append(vm.Items[0]).ToArray());
        Assert.Single(f.Prompts);
        Assert.Equal(["Vendor", "Denied", "Failed"], f.Writes);
        Assert.Equal("Vendor", Assert.Single(vm.History).ItemName);
        Assert.Equal(2, vm.DisabledCount);
        Assert.Equal(4, vm.EnabledCount);
        Assert.Equal(1, vm.ManualServiceCount);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        foreach (var detail in new[] { "1 changed.", "2 need administrator", "1 failed", "1 service", "Rescan" })
            Assert.Contains(detail, f.Status.Message);
    });

    [Fact]
    public Task MovedItem_RetainsPinNoteAndUndoAcrossReloadAndFailedUndo() => RunAsync(async f =>
    {
        var live = StartupPilotLogic.FormatRegistryLocator(RegistryHive.CurrentUser, StartupPilotLogic.RunOnceKey, "Vendor");
        var parked = StartupPilotLogic.FormatRegistryLocator(RegistryHive.CurrentUser,
            StartupPilotLogic.AutorunsDisabledKeyFor(StartupPilotLogic.RunOnceKey), "Vendor");
        f.Live.Add(Entry(locator: live));
        var vm = await f.OpenAsync();
        var row = vm.Items[0];
        await vm.SetNoteAsync(row, "Keep me");
        await vm.TogglePinnedAsync(row);
        f.Write = _ => new() { Success = true, UpdatedLocator = parked };
        await vm.BulkDisableAsync(vm.Items);
        Assert.Equal(parked, Assert.Single(vm.History).ItemLocator);
        Assert.Equal(parked, row.Locator);
        Assert.Equal($"Registry|{parked}", Assert.Single(vm.Settings.Pinned));

        vm = await f.OpenAsync();
        row = vm.Items[0];
        Assert.True(row.IsPinned);
        Assert.Equal("Keep me", row.Note);
        f.Write = _ => new() { Message = "Locked" };
        await vm.UndoLastAsync();
        Assert.Equal(StatusKind.Error, f.Status.Kind);
        Assert.False(Assert.Single(vm.History).Undone);
        Assert.False(row.Enabled);
        Assert.Equal(parked, row.Locator);
        f.Write = _ => new() { Success = true, UpdatedLocator = live };
        await vm.UndoLastAsync();
        Assert.True(row.Enabled);
        Assert.Equal(live, row.Locator);
        Assert.Equal($"Registry|{live}", Assert.Single(vm.Settings.Pinned));
        Assert.Equal("Keep me", Assert.Single(vm.Settings.Notes).Value);
        vm = await f.OpenAsync();
        Assert.True(vm.Items[0].IsPinned);
        Assert.True(vm.History[0].IsUndo);
        Assert.True(vm.History[1].Undone);
        Assert.False(vm.UndoLastCommand.CanExecute(null));
        await vm.UndoLastAsync();
        Assert.Equal(3, f.Writes.Count);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Undo_RejectsSameLocatorWithDifferentCommandEvenAfterRescan(bool rescan) => RunAsync(async f =>
    {
        f.Live.Add(Entry(command: "app.exe --original"));
        var vm = await f.OpenAsync();
        await vm.ToggleItemAsync(vm.Items[0]);
        f.Live[0] = Entry(enabled: false, command: "app.exe --other");
        if (rescan) await vm.RescanAsync();
        await vm.UndoLastAsync();
        Assert.Single(f.Writes);
        Assert.False(Assert.Single(vm.History).Undone);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.DoesNotContain("--original", await File.ReadAllTextAsync(f.FilePath));
    });

    [Fact]
    public Task LegacyHistory_LoadsWithoutFingerprintAndConfirmsCurrentCommandBeforeUndo() => RunAsync(async f =>
    {
        await File.WriteAllTextAsync(f.FilePath, """
            {
              "autoScanOnLaunch":false,
              "notes":{"Registry|Vendor":"Prior note"},
              "pinned":["Registry|Vendor"],
              "history":[{"itemName":"Vendor","itemLocator":"Vendor","scope":"HKCU","source":0,
                          "oldEnabled":true,"newEnabled":false}]
            }
            """);
        f.Live.Add(Entry(enabled: false));
        var vm = await f.OpenAsync();
        Assert.Empty(f.Scans);
        Assert.False(vm.HasScan);
        await vm.RescanAsync();
        Assert.True(vm.Items[0].IsPinned);
        Assert.Equal("Prior note", vm.Items[0].Note);
        f.Confirmed = false;
        await vm.UndoLastAsync();
        Assert.Equal("Confirm undo", Assert.Single(f.Prompts));
        Assert.Empty(f.Writes);
        Assert.False(Assert.Single(vm.History).Undone);
        f.Confirmed = true;
        await vm.UndoLastAsync();
        Assert.Single(f.Writes);
        Assert.True(vm.Items[0].Enabled);
        Assert.True(vm.History[1].Undone);
        Assert.NotNull(vm.History[0].TargetFingerprint);
    });

    [Fact]
    public Task TaskWithChangedAdditionalAction_IsRejectedEvenWhenFirstCommandIsUnchanged() => RunAsync(async f =>
    {
        static StartupItem Scheduled(string version) => new()
        {
            Source = StartupSource.TaskScheduler, Name = "Task", Locator = @"\Task", CommandLine = "first.exe",
            SourceVersion = version, Enabled = false, RequiresAdmin = true,
        };
        f.Admin = true;
        f.Live.Add(Scheduled("first.exe\0second.exe"));
        var vm = await f.OpenAsync();
        f.Live[0] = Scheduled("first.exe\0changed.exe");
        await vm.ToggleItemAsync(vm.Items[0]);
        Assert.Empty(f.Writes);
        Assert.Empty(vm.History);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
    });

    [Fact]
    public Task Service_ManualDisabledAndAutomaticUndoOneAtATime() => RunAsync(async f =>
    {
        f.Admin = true;
        f.Live.Add(Service());
        var vm = await f.OpenAsync();
        var row = vm.SelectedService = vm.Items[0];
        await vm.SetSelectedServiceDisabledAsync();
        Assert.Equal("Manual → Disabled", Assert.Single(vm.History).Action);
        Assert.Equal(1, vm.DisabledServiceCount);
        Assert.False(row.Enabled);
        await vm.SetSelectedServiceAutomaticAsync();
        Assert.True(row.Enabled);
        Assert.Equal(1, vm.AutomaticServiceCount);
        await vm.UndoLastAsync();
        Assert.Equal(ServiceStartupType.Disabled, row.ServiceStartupType);
        await vm.UndoLastAsync();
        Assert.Equal(ServiceStartupType.Manual, row.ServiceStartupType);
        Assert.Equal(1, vm.ManualServiceCount);
        Assert.Equal(4, vm.History.Count);
        Assert.Equal(3, f.Prompts.Count);
        Assert.False(vm.UndoLastCommand.CanExecute(null));
    });

    [Fact]
    public Task Service_ExternalManualToDisabledIsNotEquivalent_EvenThoughBothAreOff() => RunAsync(async f =>
    {
        f.Admin = true;
        f.Live.Add(Service());
        var vm = await f.OpenAsync();
        var row = vm.Items[0];
        f.Live[0] = Service(ServiceStartupType.Disabled);
        await vm.SetServiceStartupTypeAsync(row, ServiceStartupType.Automatic);
        Assert.Empty(f.Writes);
        Assert.Empty(vm.History);

        f.Live[0] = Service();
        await vm.SetServiceStartupTypeAsync(row, ServiceStartupType.Disabled);
        f.Live[0] = Service();
        await vm.UndoLastAsync();
        Assert.Single(f.Writes);
        Assert.False(Assert.Single(vm.History).Undone);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        await vm.RescanAsync();
        await vm.UndoLastAsync();
        Assert.Single(f.Writes);
        Assert.False(Assert.Single(vm.History).Undone);
    });

    [Fact]
    public Task Service_ReadbackMustMatchModeAndFailedUndoRemainsAvailable() => RunAsync(async f =>
    {
        f.Admin = true;
        f.Live.Add(Service());
        var vm = await f.OpenAsync();
        var row = vm.SelectedService = vm.Items[0];
        f.IgnoreWrite = true;
        await vm.SetSelectedServiceDisabledAsync();
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Empty(vm.History);
        Assert.Equal(ServiceStartupType.Manual, row.ServiceStartupType);
        f.IgnoreWrite = false;
        await vm.SetSelectedServiceDisabledAsync();
        f.Write = _ => new() { Message = "Denied", NeedsElevation = true };
        await vm.UndoLastAsync();
        Assert.False(Assert.Single(vm.History).Undone);
        Assert.True(vm.UndoLastCommand.CanExecute(null));
        Assert.Equal(ServiceStartupType.Disabled, row.ServiceStartupType);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
    });

    [Fact]
    public Task Service_RejectsUnprivilegedUnknownAndUnchangedRequests() => RunAsync(async f =>
    {
        f.Live.Add(Service());
        var vm = await f.OpenAsync();
        await vm.SetServiceStartupTypeAsync(vm.Items[0], ServiceStartupType.Automatic);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        f.Admin = true;
        vm = await f.OpenAsync();
        await vm.SetServiceStartupTypeAsync(vm.Items[0], ServiceStartupType.Unknown);
        await vm.SetServiceStartupTypeAsync(vm.Items[0], ServiceStartupType.Manual);
        Assert.Empty(f.Writes);
        Assert.Empty(f.Prompts);
        Assert.Empty(vm.History);
    });

    [Fact]
    public Task Rescan_DiscardsSupersededSnapshotAndRejectsOverlappingAndDetachedChanges() => RunAsync(async f =>
    {
        f.Live.Add(Entry());
        var vm = await f.OpenAsync();
        var old = vm.SelectedItem = vm.Items[0];
        var hold = new TaskCompletionSource<StartupScanResult>();
        var discarded = f.Snapshot();
        discarded.Items.Add(Entry("Superseded"));
        f.Scan = () => hold.Task;
        var pending = vm.RescanAsync();
        Assert.True(vm.IsScanning);
        vm.ShowMicrosoft = true;
        await vm.RescanAsync();
        await vm.ToggleItemAsync(old);
        Assert.Empty(f.Prompts);
        f.Scan = null;
        hold.SetResult(discarded);
        await pending;

        Assert.Equal([false, false, true], f.Scans);
        Assert.Equal(2, f.Recent.Items.Count);
        Assert.Same(Assert.Single(vm.Items), vm.SelectedItem);
        Assert.NotSame(old, vm.SelectedItem);
        await vm.ToggleItemAsync(old);
        await vm.BulkDisableAsync(new[] { old });
        Assert.Empty(f.Writes);
        Assert.Empty(vm.History);
        Assert.False(vm.IsBusy);
    });

    [Fact]
    public Task RescanDuringApply_WaitsForVerifiedWriteAndUsesLatestOptions() => RunAsync(async f =>
    {
        f.Live.Add(Entry());
        var vm = await f.OpenAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        f.Write = _ =>
        {
            started.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return new() { Success = true };
        };
        var pending = vm.ToggleItemAsync(vm.Items[0]);
        await started.Task;
        try
        {
            Assert.True(vm.IsApplying);
            vm.ShowMicrosoft = true;
            await vm.RescanAsync();
            await vm.ToggleItemAsync(vm.Items[0]);
            Assert.Single(f.Scans);
            Assert.Single(f.Prompts);
        }
        finally { resume.Set(); }
        await pending;
        Assert.Equal([false, true], f.Scans);
        Assert.False(Assert.Single(vm.Items).Enabled);
        Assert.Single(vm.History);
        Assert.Single(f.Writes);
        Assert.False(vm.IsBusy);
    });

    [Fact]
    public Task Registration_TracksOnlyTheUsersOwnRunEntryOnScanToggleBulkAndUndo() => RunAsync(async f =>
    {
        var locator = StartupPilotLogic.FormatRegistryLocator(RegistryHive.CurrentUser, StartupPilotLogic.RunKey, "powerdesk");
        f.Live.AddRange([Entry("PowerDesk", locator: locator), Entry("Other")]);
        var notifications = 0;
        f.Shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettings.RunAtWindowsStartup)) notifications++;
        };
        var vm = await f.OpenAsync();
        Assert.True(f.Shell.RunAtWindowsStartup);
        await vm.ToggleItemAsync(vm.Items[0]);
        Assert.False(f.Shell.RunAtWindowsStartup);
        await vm.UndoLastAsync();
        Assert.True(f.Shell.RunAtWindowsStartup);
        await vm.BulkDisableAsync(vm.Items);
        Assert.False(f.Shell.RunAtWindowsStartup);
        Assert.Equal(4, f.RegistrationSaves);
        Assert.Equal(4, notifications);
        await vm.RescanAsync();
        Assert.Equal(4, f.RegistrationSaves);
        foreach (var other in new[]
        {
            StartupPilotLogic.FormatRegistryLocator(RegistryHive.LocalMachine, StartupPilotLogic.RunKey, "PowerDesk"),
            StartupPilotLogic.FormatRegistryLocator(RegistryHive.CurrentUser, StartupPilotLogic.RunOnceKey, "PowerDesk"),
            StartupPilotLogic.FormatRegistryLocator(RegistryHive.CurrentUser, StartupPilotLogic.RunKey, "PowerDesk2"),
        })
            Assert.False(StartupPilotLogic.IsPowerDeskRegistration(Entry("PowerDesk", locator: other)));
    });

    [Fact]
    public Task Registration_FailedReadKeepsPreferenceAndFailedSaveWarns() => RunAsync(async f =>
    {
        f.Shell.RunAtWindowsStartup = true;
        f.ReadRegistration = () => throw new IOException();
        var vm = await f.OpenAsync();
        Assert.True(f.Shell.RunAtWindowsStartup);
        Assert.Equal(0, f.RegistrationSaves);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        f.ReadRegistration = () => false;
        f.SaveRegistration = () => Task.FromResult(false);
        await vm.RescanAsync();
        Assert.False(f.Shell.RunAtWindowsStartup);
        Assert.Equal(1, f.RegistrationSaves);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Contains("preference", f.Status.Message);
    });

    [Fact]
    public Task Add_MixedResultsRescanAndSelectCreatedFileWithoutReportingCompleteScan() => RunAsync(async f =>
    {
        var vm = await f.OpenAsync();
        await File.WriteAllTextAsync(f.CsvPath, "temporary file");
        f.Add = path =>
        {
            if (path == f.CsvPath) return new() { Message = "Already exists" };
            f.Live.Add(new StartupItem { Source = StartupSource.StartupFolder, Locator = "Fake.lnk", Enabled = true });
            return new() { Success = true, UpdatedLocator = "Fake.lnk" };
        };
        f.Scan = () =>
        {
            var scan = f.Snapshot();
            scan.SafeAdd(StartupSource.Service, () => throw new UnauthorizedAccessException());
            return Task.FromResult(scan);
        };
        await vm.AddStartupEntriesAsync([f.FilePath, f.CsvPath, f.FilePath]);
        Assert.Equal("Fake.lnk", vm.SelectedItem!.Locator);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Contains("Already exists", f.Status.Message);
        Assert.Contains("Services", f.Status.Message);
        Assert.Empty(vm.History);
        Assert.Equal(2, f.Scans.Count);
    });

    [Fact]
    public Task Csv_ExportsBomAndEscapedHistoryIncludingServiceModesAndReportsWriteErrors() => RunAsync(async f =>
    {
        f.Admin = true;
        f.Live.AddRange([Entry("   =É,\"value\"\r\nrow"), Service()]);
        var vm = await f.OpenAsync();
        await vm.ToggleItemAsync(vm.Items[0]);
        await vm.SetServiceStartupTypeAsync(vm.Items[1], ServiceStartupType.Disabled);
        vm.ExportHistory(f.CsvPath);
        Assert.Equal(StatusKind.Success, f.Status.Kind);
        var bytes = await File.ReadAllBytesAsync(f.CsvPath);
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
        var text = await File.ReadAllTextAsync(f.CsvPath);
        Assert.StartsWith("Timestamp,Item,Source,Scope,Old,New\r\n", text);
        Assert.Contains("\"Test service\",\"Service\",\"Service\",\"Manual\",\"Disabled\"\r\n", text);
        Assert.EndsWith("\"'   =É,\"\"value\"\"\r\nrow\",\"Registry\",\"HKCU\",\"Enabled\",\"Disabled\"\r\n", text);
        using var locked = File.Open(f.CsvPath, FileMode.Open, FileAccess.Read, FileShare.None);
        vm.ExportHistory(f.CsvPath);
        Assert.Equal(StatusKind.Error, f.Status.Kind);
    });

    [Fact]
    public Task DamagedSettings_KeepVerifiedChangeInMemoryAndWarnThatHistoryWasNotSaved() => RunAsync(async f =>
    {
        await File.WriteAllTextAsync(f.FilePath, "damaged");
        f.Live.Add(Entry());
        var vm = await f.OpenAsync();
        await vm.ToggleItemAsync(vm.Items[0]);
        Assert.Single(vm.History);
        Assert.False(f.Live[0].Enabled);
        Assert.Equal(StatusKind.Warning, f.Status.Kind);
        Assert.Equal("damaged", await File.ReadAllTextAsync(f.FilePath));
    });
}
