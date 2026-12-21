using PowerDesk.Core.Logging;
using PowerDesk.Core.Models;
using PowerDesk.Core.Navigation;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;

namespace PowerDesk.Tests.Core;

public sealed class ServicesTests
{
    [Fact]
    public void StatusService_SetUpdatesMessageAndKind()
    {
        var status = new StatusService();
        var changed = new List<string>();
        status.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? "");

        status.Set("Working", StatusKind.Warning);

        Assert.Equal("Working", status.Message);
        Assert.Equal(StatusKind.Warning, status.Kind);
        Assert.Contains(nameof(StatusService.Message), changed);
        Assert.Contains(nameof(StatusService.Kind), changed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PermissionService_RequestElevation_ReportsOutcomeAndHandsOffToShell(bool admin)
    {
        var permissions = new PermissionService(() => admin);
        var status = new StatusService();
        var shutdowns = 0;
        permissions.ShutdownHandler = () => shutdowns++;

        if (permissions.IsAdministrator)
        {
            permissions.RequestElevation(status);
            Assert.Equal("Already running as administrator.", status.Message);
            Assert.Equal(0, shutdowns);
            return;
        }

        permissions.RelaunchHandler = () => RelaunchResult.Cancelled;
        permissions.RequestElevation(status);
        Assert.Equal("Elevation cancelled.", status.Message);
        Assert.Equal(StatusKind.Warning, status.Kind);
        Assert.Equal(0, shutdowns);

        permissions.RelaunchHandler = () => RelaunchResult.Failed;
        permissions.RequestElevation(status);
        Assert.Equal(StatusKind.Error, status.Kind);
        Assert.Equal(0, shutdowns);

        permissions.RelaunchHandler = () => RelaunchResult.Started;
        permissions.RequestElevation(status);
        Assert.Equal(1, shutdowns);
    }

    [Fact]
    public void RecentActions_InsertsNewestFirstAndCapsAtFifty()
    {
        var svc = new RecentActionsService();
        for (var i = 0; i < 60; i++) svc.Add("Mod", $"action {i}");

        Assert.Equal(50, svc.Items.Count);
        Assert.Equal("action 59", svc.Items[0].Description);
        Assert.Equal("action 10", svc.Items[^1].Description);
        Assert.Equal("Mod", svc.Items[0].Module);
        Assert.Matches(@"^\d{2}:\d{2}:\d{2}$", svc.Items[0].TimestampDisplay);
    }

    [Fact]
    public void ModuleRegistry_IgnoresDuplicateIdsAndFindsById()
    {
        var reg = new ModuleRegistry();
        reg.Register(new FakeModule("A"));
        reg.Register(new FakeModule("A"));
        reg.Register(new FakeModule("B"));

        Assert.Equal(2, reg.Modules.Count);
        Assert.NotNull(reg.FindById("B"));
        Assert.Null(reg.FindById("C"));
    }

    [Fact]
    public void Search_RanksNamesBeforeKeywordsAndDescriptionsAndPreservesTieOrder()
    {
        var nav = new ToolNavigation([
            new FakeModule("Startup") { Description = "Manage files" },
            new FakeModule("Hash") { SearchKeywords = "file checksum SHA256" },
            new FakeModule("OpenFile"),
            new FakeModule("FileLockFinder"),
            new FakeModule("File"),
            new FakeModule("FileViewer"),
        ]);
        nav.Search("file");
        Assert.Equal(["File", "FileLockFinder", "FileViewer", "OpenFile", "Hash", "Startup"],
            nav.Results.Select(item => item.Module.Id));
        Assert.Equal("File", nav.Highlighted?.Module.Id);
        nav.Search("  FILE   sha-256 ");
        Assert.Equal("Hash", Assert.Single(nav.Results).Module.Id);
        nav.Search("lock FILE");
        Assert.Equal("FileLockFinder", Assert.Single(nav.Results).Module.Id);
        nav.Search("  ");
        Assert.Equal("Startup", nav.Results[0].Module.Id);
        Assert.Null(nav.Highlighted);
    }

    [Fact]
    public void Navigation_TracksStartupPerToolEvenWhileFiltered()
    {
        var nav = new ToolNavigation([new FakeModule("A"), new FakeModule("B")]);
        Assert.All(nav.Results, item => Assert.Equal(ToolState.Loading, item.State));
        nav.Search("A");
        nav.Find("A")!.CompleteStartup(ready: true);
        nav.Find("B")!.CompleteStartup(ready: false);
        Assert.Equal(ToolState.Ready, Assert.Single(nav.Results).State);
        Assert.Equal(ToolState.Failed, nav.Find("B")?.State);
        Assert.Null(nav.Find("Missing"));
    }

    [Fact]
    public void Search_HidingAnActiveToolAndMovingHighlightDoNotChangeSelection()
    {
        var nav = new ToolNavigation([new FakeModule("A"), new FakeModule("DeskB"), new FakeModule("DeskC")]);
        nav.Select("A");
        nav.Search("desk");
        Assert.DoesNotContain(nav.Results, r => r.IsSelected);
        nav.MoveHighlight(-1);
        Assert.Equal("DeskC", nav.Highlighted?.Module.Id);
        Assert.Equal(1, nav.HighlightedIndex);
        nav.MoveHighlight(1);
        Assert.Equal("DeskB", nav.Highlighted?.Module.Id);
        Assert.Equal(0, nav.HighlightedIndex);
        Assert.Single(nav.Results, r => r.IsHighlighted);
        nav.Search("no match");
        nav.MoveHighlight(1);
        Assert.Empty(nav.Results);
        Assert.Null(nav.Highlighted);
        Assert.Equal(-1, nav.HighlightedIndex);
        nav.Search("");
        Assert.Equal("A", Assert.Single(nav.Results, r => r.IsSelected).Module.Id);
        Assert.DoesNotContain(nav.Results, r => r.IsHighlighted);
        nav.Select("Dashboard");
        Assert.DoesNotContain(nav.Results, r => r.IsSelected);
    }

    [Fact]
    public async Task AppSettings_RoundTripsThroughStorageIncludingEnum()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PowerDeskTests", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "settings.json");
        var storage = new JsonStorageService(new NullLogger());

        var settings = new AppSettings
        {
            Theme = AppTheme.OledDark,
            StartMinimized = true,
            MinimizeToTrayOnClose = false,
            GlobalHotkeysEnabled = false,
            CompactSidebar = true,
            LastPage = "HashDesk",
        };
        Assert.True(await storage.SaveAsync(file, settings));
        var loaded = await storage.LoadAsync(file, () => new AppSettings());

        Assert.Equal(AppTheme.OledDark, loaded.Theme);
        Assert.True(loaded.StartMinimized);
        Assert.False(loaded.MinimizeToTrayOnClose);
        Assert.False(loaded.GlobalHotkeysEnabled);
        Assert.True(loaded.CompactSidebar);
        Assert.Equal("HashDesk", loaded.LastPage);
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task Storage_CorruptFile_FallsBackToTmpThenDefaults()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PowerDeskTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "settings.json");
        var storage = new JsonStorageService(new NullLogger());

        await File.WriteAllTextAsync(file, "{ this is not json");
        var loaded = await storage.LoadAsync(file, () => new AppSettings { LastPage = "fallback" });
        Assert.Equal("fallback", loaded.LastPage);

        await File.WriteAllTextAsync(file + ".tmp", "{\"lastPage\":\"from-tmp\"}");
        loaded = await storage.LoadAsync(file, () => new AppSettings { LastPage = "fallback" });
        Assert.Equal("from-tmp", loaded.LastPage);
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task Storage_SaveOverwritesExistingAtomically()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PowerDeskTests", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "settings.json");
        var storage = new JsonStorageService(new NullLogger());

        Assert.True(await storage.SaveAsync(file, new AppSettings { LastPage = "one" }));
        Assert.True(await storage.SaveAsync(file, new AppSettings { LastPage = "two" }));
        var loaded = await storage.LoadAsync(file, () => new AppSettings());

        Assert.Equal("two", loaded.LastPage);
        Assert.False(File.Exists(file + ".tmp"));
        Assert.False(File.Exists(file + ".bak"));
        Directory.Delete(dir, recursive: true);
    }

    private sealed class FakeModule : IPowerDeskModule
    {
        public FakeModule(string id) => Id = id;
        public string Id { get; }
        public string DisplayName => Id;
        public string Description { get; init; } = "";
        public string SearchKeywords { get; init; } = "";
        public string IconGeometry => "";
        public bool RequiresAdminForFullControl => false;
        public System.Windows.Controls.UserControl CreateView() => throw new NotSupportedException();
        public Task InitializeAsync() => Task.CompletedTask;
    }

    private sealed class NullLogger : ILogger
    {
        public string LogFilePath => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }
}
