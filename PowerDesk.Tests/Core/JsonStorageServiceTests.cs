using PowerDesk.Core.Models;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.HostProfiles.Models;
using PowerDesk.Modules.MenuDesk.Models;
using PowerDesk.Modules.MonitorDesk.Models;
using PowerDesk.Modules.PathEditor.Models;
using PowerDesk.Modules.StartupPilot.Models;
using PowerDesk.Modules.WindowSizer.Models;

namespace PowerDesk.Tests.Core;

public sealed class JsonStorageServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("PowerDeskTests-").FullName;
    private string FilePath => Path.Combine(_dir, "settings.json");
    private readonly JsonStorageService _storage = new(new NullLogger());

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Sample
    {
        public string Name { get; set; } = string.Empty;
        public int Count { get; set; }
    }

    [Fact]
    public async Task Save_ReplacesExistingSettingsAndRoundTripsUserPreferences()
    {
        Assert.True(await _storage.SaveAsync(FilePath, new AppSettings()));
        var settings = new AppSettings
        {
            Theme = AppTheme.OledDark,
            StartMinimized = true,
            MinimizeToTrayOnClose = false,
            GlobalHotkeysEnabled = false,
            CompactSidebar = true,
            LastPage = "HashDesk",
        };
        Assert.True(await _storage.SaveAsync(FilePath, settings));
        var loaded = await _storage.LoadAsync(FilePath, () => new AppSettings());

        Assert.Equal(AppTheme.OledDark, loaded.Theme);
        Assert.True(loaded.StartMinimized);
        Assert.False(loaded.MinimizeToTrayOnClose);
        Assert.False(loaded.GlobalHotkeysEnabled);
        Assert.True(loaded.CompactSidebar);
        Assert.Equal("HashDesk", loaded.LastPage);
        Assert.False(File.Exists(FilePath + ".tmp"));
        Assert.False(File.Exists(FilePath + ".bak"));
    }

    [Fact]
    public async Task Load_MissingFile_ReturnsFactoryValue()
    {
        var file = Path.Combine(_dir, "missing", "settings.json");
        var loaded = await _storage.LoadAsync(file, () => new Sample { Name = "default", Count = 3 });
        Assert.Equal("default", loaded.Name);
        Assert.True(await _storage.SaveAsync(file, loaded));
        Assert.Equal(3, (await _storage.LoadAsync(file, () => new Sample())).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("null")]
    [InlineData("{broken")]
    [InlineData("{\"name\":null}")]
    public async Task InvalidPrimary_PreventsDefaultOverwriteUntilSuccessfulReload(string original)
    {
        await File.WriteAllTextAsync(FilePath, original);
        var defaults = await _storage.LoadAsync(FilePath, () => new Sample { Name = "default" });
        Assert.Equal("default", defaults.Name);
        Assert.Contains(FilePath, _storage.ReadOnlyPaths);
        Assert.False(await _storage.SaveAsync(FilePath, defaults));
        Assert.Equal(original, await File.ReadAllTextAsync(FilePath));
        Assert.False(File.Exists(FilePath + ".tmp"));
        Assert.True(await _storage.SaveAsync(Path.Combine(_dir, "other.json"), defaults));

        await File.WriteAllTextAsync(FilePath, "{\"name\":\"restored\"}");
        var restored = await _storage.LoadAsync(FilePath, () => new Sample());
        Assert.Equal("restored", restored.Name);
        Assert.Empty(_storage.ReadOnlyPaths);
        Assert.True(await _storage.SaveAsync(FilePath, restored));
    }

    [Fact]
    public async Task UnreadablePrimary_DoesNotReplaceTemporarilyLockedSettingsWithAnOlderCopy()
    {
        await File.WriteAllTextAsync(FilePath, "{\"name\":\"original\"}");
        await File.WriteAllTextAsync(FilePath + ".tmp", "{\"name\":\"older\"}");
        Sample result;
        using (File.Open(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await _storage.LoadAsync(FilePath, () => new Sample());
        }
        Assert.Equal("older", result.Name);
        Assert.False(await _storage.SaveAsync(FilePath, result));
        Assert.Contains("original", await File.ReadAllTextAsync(FilePath));
        Assert.Contains("older", await File.ReadAllTextAsync(FilePath + ".tmp"));
    }

    [Theory]
    [InlineData(".tmp", true)]
    [InlineData(".tmp", false)]
    [InlineData(".bak", true)]
    [InlineData(".bak", false)]
    public async Task Recovery_PromotesCopyAndRetainsDamagedOriginal(string suffix, bool damaged)
    {
        if (damaged)
        {
            await File.WriteAllTextAsync(FilePath, "broken");
            var fallback = await _storage.LoadAsync(FilePath, () => new Sample { Name = "fallback" });
            Assert.Equal("fallback", fallback.Name);
            Assert.Contains(FilePath, _storage.ReadOnlyPaths);
        }
        await File.WriteAllTextAsync(FilePath + suffix, "{\"name\":\"intact\"}");

        var loaded = await _storage.LoadAsync(FilePath, () => new Sample());
        Assert.Equal("intact", loaded.Name);
        Assert.Empty(_storage.ReadOnlyPaths);
        Assert.Contains("intact", await File.ReadAllTextAsync(FilePath));
        Assert.False(File.Exists(FilePath + suffix));
        var originals = Directory.GetFiles(_dir, "*.unreadable-*");
        if (damaged) Assert.Equal("broken", await File.ReadAllTextAsync(Assert.Single(originals)));
        else Assert.Empty(originals);
        Assert.True(await _storage.SaveAsync(FilePath, loaded));
    }

    [Fact]
    public async Task ValidPrimary_WinsOverStaleRecoveryFiles()
    {
        await File.WriteAllTextAsync(FilePath, "{\"Name\":\"primary\"}");
        await File.WriteAllTextAsync(FilePath + ".tmp", "{\"Name\":\"stale\"}");
        var loaded = await _storage.LoadAsync(FilePath, () => new Sample());
        Assert.Equal("primary", loaded.Name);
    }

    [Fact]
    public async Task BrokenTemporaryFileAlone_IsPreserved()
    {
        await File.WriteAllTextAsync(FilePath + ".tmp", "interrupted");
        var loaded = await _storage.LoadAsync(FilePath, () => new Sample());
        Assert.False(await _storage.SaveAsync(FilePath, loaded));
        Assert.False(File.Exists(FilePath));
        Assert.Equal("interrupted", await File.ReadAllTextAsync(FilePath + ".tmp"));
    }

    [Fact]
    public async Task ModelValidation_RejectsBadDataBeforeItCanBeSaved()
    {
        const string original = "{\"count\":-1}";
        await File.WriteAllTextAsync(FilePath, original);
        var loaded = await _storage.LoadAsync(FilePath, () => new Sample(), s => s.Count >= 0);
        Assert.Equal(0, loaded.Count);
        Assert.False(await _storage.SaveAsync(FilePath, loaded));
        Assert.Equal(original, await File.ReadAllTextAsync(FilePath));
    }

    [Fact]
    public async Task AppAndAllPersistentModules_ReadExistingJsonAndProtectDamagedFiles()
    {
        await Check<AppSettings>("lastPage", "\"HashDesk\"", s => s.LastPage == "HashDesk");
        await Check<StartupPilotSettings>("notes", "{\"item\":\"note\"}", s => s.Notes["item"] == "note");
        await Check<WindowSizerSettings>("autoRefreshSeconds", "4", s => s.AutoRefreshSeconds == 4);
        await Check<MonitorDeskSettings>("layoutPresets", "[{\"name\":\"desk\"}]", s => s.LayoutPresets.Single().Name == "desk");
        await Check<HostProfilesSettings>("profiles", "[{\"name\":\"local\"}]", s => s.Profiles.Single().Name == "local");
        await Check<PathEditorSettings>("backups", "[{\"value\":\"%SystemRoot%\"}]", s => s.Backups.Single().Value == "%SystemRoot%");
        await Check<MenuDeskSettings>("history", "[{\"switches\":[{\"kind\":0,\"class\":\"*\",\"key\":\"tool\"}]}]",
            s => s.History.Single().Switches.Single() == new MenuSwitch(MenuSwitchKind.Command, "*", "tool"));

        async Task Check<T>(string key, string value, Func<T, bool> matches) where T : class, new()
        {
            var file = Path.Combine(_dir, typeof(T).Name + ".json");
            await File.WriteAllTextAsync(file, $"{{\"{key}\":{value}}}");
            var settings = await _storage.LoadAsync(file, () => new T());
            Assert.True(matches(settings));
            Assert.True(await _storage.SaveAsync(file, settings));
            Assert.True(matches(await _storage.LoadAsync(file, () => new T())));
            await File.WriteAllTextAsync(file, $"{{\"{key}\":null}}");
            var fallback = await _storage.LoadAsync(file, () => new T());
            Assert.False(await _storage.SaveAsync(file, fallback));
        }
    }
}
