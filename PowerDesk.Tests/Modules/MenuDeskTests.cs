using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PowerDesk.Modules.MenuDesk.Models;
using PowerDesk.Modules.MenuDesk.Services;

namespace PowerDesk.Tests.Modules;

public sealed class MenuDeskTests
{
    private const string Vendor = "{11111111-2222-3333-4444-555555555555}";
    private const string Other = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}";
    private const string Blocked = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";
    private static readonly string Shell32 = Path.Combine(Environment.SystemDirectory, "shell32.dll");

    /// <summary>Two throwaway registry files stand in for the user's and the machine's hives. Nothing reaches the live registry.</summary>
    private sealed class Hives : IDisposable
    {
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegLoadAppKeyW(string file, out SafeRegistryHandle key, int access, int options, int reserved);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegCreateKeyExW(SafeRegistryHandle key, string path, int reserved, string? cls, int options, int access,
            nint security, out SafeRegistryHandle result, nint disposition);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegSetValueExW(SafeRegistryHandle key, string name, int reserved, int type, byte[] data, int size);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved, out int type, [Out] byte[] data, ref int size);

        private const int AllAccess = 0xF003F, CreateLink = 2, LinkValue = 6;
        private readonly string _dir = Directory.CreateTempSubdirectory("PowerDeskTests-").FullName;
        public string Folder => _dir;
        public readonly RegistryKey User, Machine;
        public readonly MenuRegistry Registry;
        public MenuScanSources Sources = new();

        /// <param name="administrator">False when MenuDesk can only read the machine's hive. The test itself can always write to it.</param>
        public Hives(bool administrator = true)
        {
            (User, Machine) = (Load("user"), Load("machine"));
            User.CreateSubKey(@"Software\Classes").Dispose();
            // Windows ships with these, so that Explorer opens folders and drives whatever else is registered.
            foreach (var cls in new[] { "Directory", "Drive" }) Set(Machine, $@"Software\Classes\{cls}\shell", "", "none");
            Registry = new(User, administrator ? Machine : Machine.OpenSubKey("")!);
        }

        private RegistryKey Load(string name)
        {
            Assert.Equal(0, RegLoadAppKeyW(Path.Combine(_dir, name + ".dat"), out var handle, AllAccess, 0, 0));
            return RegistryKey.FromHandle(handle);
        }

        public void Dispose()
        {
            Registry.Dispose();
            Machine.Dispose();
            Directory.Delete(_dir, recursive: true);
        }

        public static void Set(RegistryKey hive, string path, string name, object value)
        {
            using var key = hive.CreateSubKey(path);
            key.SetValue(name, value);
        }

        public static bool Exists(RegistryKey hive, string path)
        {
            using var key = hive.OpenSubKey(path);
            return key is not null;
        }

        /// <summary>Writes a value as an app can, whether or not .NET has a type for it.</summary>
        public static void SetRaw(RegistryKey hive, string path, string name, int type, params byte[] data)
        {
            using var key = hive.CreateSubKey(path);
            // Windows completes text that has no end when zeros happen to follow it in memory.
            Assert.Equal(0, RegSetValueExW(key.Handle, name, 0, type, [.. data, 0xFF, 0xFF], data.Length));
        }

        /// <summary>A key that Windows refuses to open: a link to one that only the system can read.</summary>
        public static void Unreadable(RegistryKey hive, string path)
        {
            Assert.Equal(0, RegCreateKeyExW(hive.Handle, path, 0, null, CreateLink, AllAccess, 0, out var link, 0));
            using (link)
            {
                var target = Encoding.Unicode.GetBytes(@"\Registry\Machine\SECURITY");
                Assert.Equal(0, RegSetValueExW(link, "SymbolicLinkValue", 0, LinkValue, target, target.Length));
            }
        }

        public static void Command(RegistryKey hive, string cls, string verb, string text = "", string command = "notepad.exe \"%1\"",
            params string[] flags)
        {
            var path = $@"Software\Classes\{cls}\shell\{verb}";
            Set(hive, path, "", text);
            Set(hive, path + @"\command", "", command);
            foreach (var flag in flags) Set(hive, path, flag, "");
        }

        public static void Handler(RegistryKey hive, string cls, string key, string value) =>
            Set(hive, $@"Software\Classes\{cls}\shellex\ContextMenuHandlers\{key}", "", value);

        public void Component(string clsid, string name, string file)
        {
            Set(Machine, $@"Software\Classes\CLSID\{clsid}", "", name);
            Set(Machine, $@"Software\Classes\CLSID\{clsid}\InprocServer32", "", file);
        }

        public MenuScan Scan() => new MenuScanner(new NullLogger(), Registry, Sources).Scan();
        public MenuEntry Find(string name) => Scan().Entries.Single(e => e.Name == name);

        /// <summary>Every key and value in a hive, to prove that a change can be fully reversed.</summary>
        public static string Dump(RegistryKey key, string path = "")
        {
            // Windows always has the parents of the block list, so they are not PowerDesk's to remove.
            if (path.Equals(@"\Software\Microsoft", StringComparison.Ordinal) && !DumpAll(key, path).Contains('|')) return string.Empty;
            return DumpAll(key, path);
        }

        private static string DumpAll(RegistryKey key, string path)
        {
            var lines = key.GetValueNames().Order().Select(n => $"{path}|{n}={Raw(key, n)}").ToList();
            foreach (var name in key.GetSubKeyNames())
            {
                using var child = key.OpenSubKey(name)!;
                var content = Dump(child, $@"{path}\{name}");
                if (content.Length > 0 || name != "Microsoft") lines.Add($@"{path}\{name}");
                lines.Add(content);
            }
            return string.Join("\n", lines.Where(l => l.Length > 0));
        }

        private static string Raw(RegistryKey key, string name)
        {
            var (data, size) = (new byte[4096], 4096);
            Assert.Equal(0, RegQueryValueExW(key.Handle, name, 0, out var type, data, ref size));
            return $"{type}:{Convert.ToHexString(data, 0, size)}";
        }
    }

    private static MenuSwitch Command(string cls, string verb) => new(MenuSwitchKind.Command, cls, verb);
    private static MenuSwitch Handler(string cls, string key) => new(MenuSwitchKind.Handler, cls, key);
    private static MenuSwitch Component(string clsid) => new(MenuSwitchKind.Component, "", clsid);

    // ------------------------------------------------------------------ double-click

    // Each expected value was read from a menu that Windows built with these keys.
    [Theory]
    [InlineData("App.File", null, "alpha,beta", "alpha")]
    [InlineData("App.File", null, "alpha,open", "open")]
    [InlineData("App.File", "", "alpha,open", "open")]
    [InlineData("App.File", " ", "alpha,open", "alpha")]
    [InlineData("App.File", "gamma", "alpha,gamma,open", "gamma")]
    [InlineData("App.File", "gamma beta", "alpha,beta", "beta")]
    [InlineData("App.File", "missing", "alpha,open", "alpha")]
    [InlineData("App.File", "none", "alpha,beta", "alpha")]
    [InlineData("App.File", null, "_first,alpha,Beta", "alpha")]
    [InlineData("App.File", null, "", null)]
    [InlineData("Directory", "none", "alpha,open", null)]
    [InlineData("Directory", null, "alpha,beta", "alpha")]
    [InlineData("Drive", "beta", "alpha,beta", "beta")]
    [InlineData("Folder", null, "aaa,open", "open")]
    [InlineData("*", null, "alpha,beta", null)]
    [InlineData(@"SystemFileAssociations\image", null, "edit,print", null)]
    public void DoubleClickCommand_MatchesTheMenuWindowsBuilds(string cls, string? listed, string shown, string? expected) =>
        Assert.Equal(expected, MenuDeskLogic.DoubleClickCommand(cls, listed, shown.Split(',', StringSplitOptions.RemoveEmptyEntries)));

    // ------------------------------------------------------------------ names

    [Theory]
    [InlineData("Open with &Code", "Open with Code")]
    [InlineData("Search && replace", "Search & replace")]
    [InlineData("7-Zip(&7)", "7-Zip")]
    [InlineData("&Open\tCtrl+O", "Open")]
    [InlineData(null, "")]
    public void CleanLabel_ShowsTextAsTheMenuDoes(string? text, string expected) => Assert.Equal(expected, MenuDeskLogic.CleanLabel(text));

    [Theory]
    [InlineData("Edit with &ShareX", "ShareX", false, "Edit with ShareX")]
    [InlineData("", "runas", false, "Run as administrator")]
    [InlineData(null, "PlayWithVLC", false, "PlayWithVLC")]
    [InlineData(null, "SpotlightNextImage", true, "Spotlight Next Image")]
    [InlineData("Notepad++ Context menu", "ANotepad++64", true, "Notepad++")]
    public void CommandName_FallsBackFromTextToTheKey(string? text, string verb, bool component, string expected) =>
        Assert.Equal(expected, MenuDeskLogic.CommandName(text, verb, component));

    [Theory]
    [InlineData("7-Zip Shell Extension", "7-Zip Shell Extension", "7-Zip", "7-Zip", "7-Zip")]
    [InlineData("RUShellExt Class", "Revo Uninstaller Pro Shell Extension", "Revo", "RUShellExt", "Revo Uninstaller Pro")]
    [InlineData("FileConverterExtension.FileConverterExtension", "FileConverterExtension", "", "FileConverterExtension", "File Converter")]
    [InlineData(null, null, null, "DriveFS 28 or later", "DriveFS 28 or later")]
    [InlineData(null, "Client tools", null, "Cloud Files", "Cloud Files")]
    [InlineData(null, null, null, "OpenTerminalHere", "Open Terminal Here")]
    [InlineData(null, null, null, "WinRAR", "WinRAR")]
    [InlineData(null, null, null, Vendor, Vendor)]
    public void ComponentName_UsesTheClearestText(string? registered, string? description, string? product, string key, string expected) =>
        Assert.Equal(expected, MenuDeskLogic.ComponentName(Vendor, registered, description, product, key));

    [Fact]
    public void ComponentName_PrefersTheWordsExplorerShows()
    {
        Assert.Equal("Send to", MenuDeskLogic.ComponentName("{7BA4C740-9E81-11CF-99D3-00AA004AE837}", "Microsoft SendTo Service", null, null, "SendTo"));
        Assert.Equal("Edit in Notepad", MenuDeskLogic.AppName("{CA6CC9F1-867A-481E-951E-A28C5E4F01EA}", "Windows Notepad", "Edit", several: true));
        Assert.Equal("Contoso", MenuDeskLogic.AppName(Vendor, "Contoso Context Menu", "ShareFile", several: false));
        Assert.Equal("Contoso: Share File", MenuDeskLogic.AppName(Vendor, "Contoso Context Menu", "ShareFile", several: true));
    }

    // ------------------------------------------------------------------ IDs and files

    [Theory]
    [InlineData("{11111111-2222-3333-4444-555555555555}", true)]
    [InlineData(" {11111111-2222-3333-4444-555555555555} ", false)]
    [InlineData("11111111-2222-3333-4444-555555555555", false)]
    [InlineData(MenuDeskLogic.Marker, false)]
    [InlineData(null, false)]
    public void HandlerId_AcceptsOnlyWhatExplorerLoads(string? text, bool valid) => Assert.Equal(valid, MenuDeskLogic.HandlerId(text) is not null);

    [Theory]
    [InlineData(@"C:\App\app.exe,-101", @"C:\App\app.exe")]
    [InlineData(@"""C:\App\app.exe"",0", @"C:\App\app.exe")]
    [InlineData(@"C:\App, Inc\app.ico", @"C:\App, Inc\app.ico")]
    [InlineData("imageres.dll,-5302", "")]
    [InlineData(null, "")]
    public void IconFile_KeepsFilesThatCarryTheirOwnIcon(string? icon, string expected) => Assert.Equal(expected, MenuDeskLogic.IconFile(icon));

    [Fact]
    public void ComponentFile_FindsTheRealFile()
    {
        Assert.Equal(@"C:\App\menu.dll", MenuDeskLogic.ComponentFile(@"""C:\App\menu.dll""", null));
        Assert.Equal(@"C:\App\My Menu.dll", MenuDeskLogic.ComponentFile("mscoree.dll", "file:///C:/App/My%20Menu.dll"));
        Assert.Equal(@"C:\App\menu.dll", MenuDeskLogic.ComponentFile(@"%SystemRoot%\System32\mscoree.dll", "file:///C:/App/menu.dll"));
        Assert.Equal("", MenuDeskLogic.ComponentFile(null, null));
        Assert.True(MenuDeskLogic.IsBuiltIntoExplorer(@"C:\Windows\System32\SHELL32.dll"));
        Assert.False(MenuDeskLogic.IsBuiltIntoExplorer(@"C:\App\myshell32.dll"));
    }

    // ------------------------------------------------------------------ manifests and places

    [Fact]
    public void ParseManifest_ReadsBothKindsOfDeclaration()
    {
        const string manifest = """
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:d4="urn:d4" xmlns:d5="urn:d5" xmlns:d9="urn:d9">
              <Applications><Application><Extensions>
                <d4:Extension Category="windows.fileExplorerContextMenus"><d4:FileExplorerContextMenus>
                  <d5:ItemType Type="Directory"><d5:Verb Id="Open" Clsid="11111111-2222-3333-4444-555555555555"/></d5:ItemType>
                  <d5:ItemType Type=".txt"><d5:Verb Id="Bad" Clsid="nonsense"/></d5:ItemType>
                </d4:FileExplorerContextMenus></d4:Extension>
                <d9:Extension Category="windows.fileExplorerClassicContextMenuHandler"><d9:FileExplorerClassicContextMenuHandler>
                  <d9:ExtensionHandler Type="*" Clsid="aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"/>
                </d9:FileExplorerClassicContextMenuHandler></d9:Extension>
                <d4:Extension Category="windows.protocol"/>
              </Extensions></Application></Applications>
            </Package>
            """;

        Assert.Equal([(Vendor, "Directory", "Open"), (Other, "*", "")], MenuDeskLogic.ParseManifest(manifest));
        Assert.Empty(MenuDeskLogic.ParseManifest("not xml, and it declares no menu"));
        Assert.ThrowsAny<Exception>(() => MenuDeskLogic.ParseManifest("windows.fileExplorerContextMenus <broken"));
    }

    [Theory]
    [InlineData(false, "", null, false, "", null)]
    [InlineData(false, "", null, true, "Shift", "Appears only when you hold Shift as you right-click.")]
    [InlineData(true, @"C:\Gone\tool.exe", null, false, "Missing", "The file behind this entry could not be found.")]
    [InlineData(true, "", null, true, "Missing", "What this entry runs is no longer installed.")]
    [InlineData(false, "", "Q:", true, "No drive", "The file behind this entry is on drive Q:, which is not available right now.")]
    public void Details_ExplainEveryLabelThatApplies(bool missing, string file, string? drive, bool shift, string flag, string? note)
    {
        var place = (MenuDeskLogic.ClassFor("Directory"), new MenuLocation { ShiftOnly = shift, IsOn = true });
        var entry = new MenuEntry
        {
            Name = "Tool", Publisher = "Contoso", IsMissing = missing, MissingFile = file, MissingDrive = drive, Placements = MenuDeskLogic.Placements([place]),
        };

        Assert.Equal((flag, note, "Command from Contoso"), (entry.Flag, entry.FlagNote, entry.Origin));
        var details = MenuDeskLogic.Details(entry);
        Assert.Equal((note is not null, shift), (note is not null && details.Contains(note), details.Contains("hold Shift")));
    }

    [Theory]
    [InlineData(true, true, "On")]
    [InlineData(true, false, "Partly on")]
    [InlineData(false, true, "Partly on")]
    [InlineData(false, false, "Off")]
    public void Status_CountsPlacesThatCannotBeChanged(bool folders, bool drives, string expected)
    {
        var entry = new MenuEntry
        {
            Placements = MenuDeskLogic.Placements([
                (MenuDeskLogic.ClassFor("Directory"), new() { Switch = Command("Directory", "Tool"), IsOn = folders }),
                (MenuDeskLogic.ClassFor("Drive"), new() { LockReason = "Locked.", IsOn = drives })]),
        };

        Assert.Equal((expected, folders, null), (entry.StatusLabel, entry.IsOn, entry.LockReason));
        Assert.Equal([null, "Locked."], entry.Placements.Select(p => p.LockReason));
    }

    [Fact]
    public void Placements_KeepAFixedOrderAndPutFileTypesOnOneLine()
    {
        static (MenuClass, MenuLocation) At(MenuClass cls) => (cls, new() { FileTypes = cls.FileTypes });
        var lines = MenuDeskLogic.Placements(
        [
            At(MenuDeskLogic.TypeClass("App.Movie", [".mkv", ".avi"])),
            At(MenuDeskLogic.ClassFor("Drive")),
            At(MenuDeskLogic.ClassFor(@"SystemFileAssociations\image")),
            At(MenuDeskLogic.ClassFor(@"SystemFileAssociations\.AVI")),
            At(MenuDeskLogic.ClassFor("directory")),
        ]);

        Assert.Equal(["Folders", "Drives", "Images, .avi, .mkv"], lines.Select(l => l.Text));
        Assert.Equal(3, lines[^1].Locations.Count);
        Assert.Equal("a, b, c, d", MenuDeskLogic.Shorten(["a", "b", "c", "d"], 3));
        Assert.Equal("a, b, c and 2 more", MenuDeskLogic.Shorten(["a", "b", "c", "d", "e"], 3));
    }

    // ------------------------------------------------------------------ registry writes

    [Fact]
    public void Command_TurnsOffWithOneUserValueAndLeavesNoTraceWhenTurnedOn()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "Directory", "OpenHere", "Open here");
        var (user, machine) = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));

        hives.Registry.Write(Command("Directory", "OpenHere"), on: false, "Open here");

        using (var key = hives.User.OpenSubKey(@"Software\Classes\Directory\shell\OpenHere")!)
        {
            Assert.Equal(["ProgrammaticAccessOnly"], key.GetValueNames());
            Assert.Equal(MenuDeskLogic.Marker, key.GetValue("ProgrammaticAccessOnly"));
        }
        Assert.Equal(new MenuSwitchState(false, true, false, "Open here\nnotepad.exe \"%1\""), hives.Registry.Read(Command("Directory", "openhere")));

        hives.Registry.Write(Command("Directory", "OpenHere"), on: true, "Open here");

        Assert.Equal(user, Hives.Dump(hives.User));
        Assert.Equal(machine, Hives.Dump(hives.Machine));
    }

    [Fact]
    public void Command_KeepsAnAppsOwnKeyAndRemovesTheOlderFlag()
    {
        using var hives = new Hives();
        Hives.Command(hives.User, "*", "Tool", "Tool");
        var before = Hives.Dump(hives.User);

        hives.Registry.Write(Command("*", "Tool"), on: false, "Tool");
        hives.Registry.Write(Command("*", "Tool"), on: true, "Tool");
        Assert.Equal(before, Hives.Dump(hives.User));

        Hives.Set(hives.User, @"Software\Classes\*\shell\Tool", "LegacyDisable", "");
        Assert.Equal((false, false), (hives.Registry.Read(Command("*", "Tool"))!.IsOn, hives.Registry.Read(Command("*", "Tool"))!.IsOurs));
        hives.Registry.Write(Command("*", "Tool"), on: true, "Tool");
        Assert.Equal(before, Hives.Dump(hives.User));
    }

    [Fact]
    public void Command_ThatDoubleClickRunsStaysOn()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "App.File", "alpha", flags: "Extended");
        Hives.Command(hives.Machine, "App.File", "beta");
        Hives.Command(hives.Machine, "App.File", "gamma");
        var before = Hives.Dump(hives.User);
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));

        // An app can change what double-click runs while the list is open, or between a change and its undo.
        Assert.Equal(MenuController.Stale, controller.Set([new(Command("App.File", "BETA"), "beta", IsOn: true)], on: false).Error);
        Assert.Null(controller.Set([new(Command("App.File", "BETA"), "beta")], on: false).Error);
        Assert.Equal(before, Hives.Dump(hives.User));

        hives.Registry.Write(Command("App.File", "gamma"), on: false, "gamma");
        Assert.False(hives.Registry.Read(Command("App.File", "gamma"))!.IsOn);
    }

    [Fact]
    public void Handler_IsCoveredForTheUserAndRestored()
    {
        using var hives = new Hives();
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);
        Hives.Set(hives.User, @"Software\Classes\*\shellex\ContextMenuHandlers\Neighbour", "", Other);
        var (user, machine) = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));

        hives.Registry.Write(Handler("*", "Vendor"), on: false, "Vendor");
        Assert.Equal(new MenuSwitchState(false, true, false, Vendor), hives.Registry.Read(Handler("*", "Vendor")));
        hives.Registry.Write(Handler("*", "Vendor"), on: true, "Vendor");

        Assert.Equal(new MenuSwitchState(true, false, false, Vendor), hives.Registry.Read(Handler("*", "Vendor")));
        Assert.Equal(user, Hives.Dump(hives.User));
        Assert.Equal(machine, Hives.Dump(hives.Machine));
    }

    [Theory]
    [InlineData("nobody", "On")]
    [InlineData("user", "Off")]
    [InlineData("everyone", "Off for all users")]
    public void Handler_IsScannedAgainWhenAnotherToolBlockedIt(string blockedFor, string status)
    {
        using var hives = new Hives();
        hives.Component(Vendor, "Vendor", @"C:\Missing\vendor.dll");
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);
        hives.Registry.Write(Handler("*", "Vendor"), on: false, "Vendor");
        if (blockedFor != "nobody") Hives.Set(blockedFor == "user" ? hives.User : hives.Machine, Blocked, Vendor, "Another tool");

        var change = new MenuController(new NullLogger(), new RegistrySystem(hives))
            .Set([new(Handler("*", "Vendor"), "Vendor", IsOn: false, Vendor)], on: true);

        Assert.Equal((null, 1, blockedFor != "nobody"), (change.Error, change.Changed.Count, change.RequiresRescan));
        Assert.Equal(status, hives.Find("Vendor").StatusLabel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Handler_NeverReplacesAnAppsOwnRegistration(bool on)
    {
        using var hives = new Hives();
        Hives.Handler(hives.User, "*", "Vendor", Vendor);
        var before = Hives.Dump(hives.User);

        Assert.Throws<InvalidOperationException>(() => hives.Registry.Write(Handler("*", "Vendor"), on, "Vendor"));

        Assert.Equal(before, Hives.Dump(hives.User));
        Assert.True(hives.Registry.Read(Handler("*", "Vendor"))!.IsLocked);
    }

    [Fact]
    public void Component_UsesTheBlockListAndKeepsOtherEntries()
    {
        using var hives = new Hives();
        var empty = Hives.Dump(hives.User);
        hives.Registry.Write(Component(Vendor), on: false, "Contoso");
        using (var list = hives.User.OpenSubKey(Blocked)!) Assert.Equal("Hidden by PowerDesk: Contoso", list.GetValue(Vendor));
        Assert.Equal(new MenuSwitchState(false, true, false, "", "Hidden by PowerDesk: Contoso"),
            hives.Registry.Read(Component(Vendor.ToLowerInvariant())));

        Hives.Set(hives.User, Blocked, Other, "Blocked by hand");
        hives.Registry.Write(Component(Vendor), on: true, "Contoso");
        using (var list = hives.User.OpenSubKey(Blocked)!) Assert.Equal([Other], list.GetValueNames());
        Assert.False(hives.Registry.Read(Component(Other))!.IsOurs);

        hives.Registry.Write(Component(Other), on: true, "Other");
        Assert.Null(hives.User.OpenSubKey(Blocked));
        Assert.Throws<ArgumentException>(() => hives.Registry.Write(Component("Vendor"), on: false, "Vendor"));
        Assert.Equal(empty, Hives.Dump(hives.User));
    }

    [Fact]
    public void Undo_PutsBackWhatAnotherToolHadSet()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "*", "New", "New");
        Hives.Command(hives.Machine, "*", "Old", "Old");
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);
        Hives.Set(hives.User, @"Software\Classes\*\shell\New", "ProgrammaticAccessOnly", "");
        Hives.Set(hives.User, @"Software\Classes\*\shell\Old", "LegacyDisable", "");
        Hives.Set(hives.User, @"Software\Classes\*\shellex\ContextMenuHandlers\Vendor", "", "-" + Vendor);
        Hives.Set(hives.User, Blocked, Other, "");
        // Once it is back on, double-click runs this one, but undo still has to hide it again.
        Hives.Command(hives.Machine, "App.File", "open", "Open");
        Hives.Command(hives.Machine, "App.File", "edit", "Edit");
        Hives.Set(hives.User, @"Software\Classes\App.File\shell\open", "ProgrammaticAccessOnly", "");
        var before = Hives.Dump(hives.User);
        MenuSwitch[] switches = [Command("*", "New"), Command("*", "Old"), Handler("*", "Vendor"), Component(Other), Command("App.File", "open")];
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));

        var change = controller.Set(switches.Select(s => new MenuRequest(s, "Entry")), on: true);
        Assert.All(switches, s => Assert.True(hives.Registry.Read(s)!.IsOn));
        var undo = controller.Set(change.Changed.Select(s => new MenuRequest(s, "Entry")), on: false);

        Assert.Equal((null, switches.Length), (undo.Error, undo.Changed.Count));
        Assert.Equal(before, Hives.Dump(hives.User));
        Assert.All(switches, s => Assert.False(hives.Registry.Read(s)!.IsOurs)); // Restore all leaves them off.
    }

    [Fact]
    public void Undo_KeepsTheNameInPowerDesksOwnBlock()
    {
        using var hives = new Hives();
        hives.Registry.Write(Component(Vendor), on: false, "Archiver"); // The only name left once the extension is uninstalled.
        var before = Hives.Dump(hives.User);
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));

        var change = controller.Set([new(Component(Vendor), "2 entries")], on: true);
        controller.Set(change.Changed.Select(s => new MenuRequest(s, "2 entries")), on: false);

        Assert.Equal(before, Hives.Dump(hives.User));
    }

    [Fact]
    public void Command_ChangesEvenIfItsNeighbourCannotBeRead()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "App.File", "beta");
        Hives.Command(hives.Machine, "App.File", "gamma");
        Hives.Unreadable(hives.Machine, @"Software\Classes\App.File\shell\alpha");
        Assert.ThrowsAny<Exception>(() => hives.Registry.ReadCommand("App.File", "alpha"));
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));

        foreach (var on in new[] { false, true })
        {
            var change = controller.Set([new(Command("App.File", "gamma"), "gamma", !on)], on);
            Assert.Equal((null, 1), (change.Error, change.Changed.Count));
            Assert.Equal(on, hives.Registry.Read(Command("App.File", "gamma"))!.IsOn);
        }
        Assert.True(hives.Registry.Read(Command("App.File", "beta"))!.IsLocked); // Double-click runs the first one it can read.
    }

    [Fact]
    public void Read_ReportsWhatTheUserCannotOverride()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "*", "Retired", flags: "LegacyDisable");
        Hives.Set(hives.Machine, Blocked, Vendor, "");
        Hives.Handler(hives.Machine, "*", Other, "");

        Assert.Equal((false, true), Flags(hives.Registry.Read(Command("*", "Retired"))));
        Assert.Equal((false, true), Flags(hives.Registry.Read(Component(Vendor))));
        Assert.Equal((true, true), Flags(hives.Registry.Read(Handler("*", Other))));
        Assert.Null(hives.Registry.Read(Command("*", "Missing")));
        Assert.Null(hives.Registry.Read(Handler("*", "Missing")));

        static (bool, bool) Flags(MenuSwitchState? state) => (state!.IsOn, state.IsLocked);
    }

    // ------------------------------------------------------------------ scan

    [Fact]
    public void Scan_ShowsOneRowForACommandInSeveralPlaces()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "Directory", "Tool", "Open with &Tool", "\"C:\\Missing\\tool.exe\" \"%1\"");
        Hives.Command(hives.Machine, @"Directory\Background", "Tool", "Open with &Tool", "\"C:\\Missing\\tool.exe\" \"%V\"");
        Hives.Command(hives.User, "Drive", "Tool", "Open with &Tool", "\"C:\\Missing\\tool.exe\" \"%1\"", "Extended");
        Hives.Command(hives.User, "Drive", "Other", "Open with &Tool", "\"C:\\Missing\\other.exe\" \"%1\"");
        hives.Registry.Write(Command("Directory", "Tool"), on: false, "Open with Tool");

        var tool = hives.Scan().Entries.Single(e => e.Program == @"C:\Missing\tool.exe");

        Assert.Equal(("Open with Tool", "Folders, Folder background, Drives", "Partly on"), (tool.Name, tool.PlacesLabel, tool.StatusLabel));
        Assert.True(tool.HasPlaceSwitches && tool.IsMissing && tool.IsOurs && !tool.ShiftOnly && !tool.IsWindows);
        Assert.Equal([false, true, true], tool.Placements.Select(p => p.IsOn));
        Assert.StartsWith(@"HKLM\Software\Classes\Directory\shell\Tool", tool.RegistryPaths);
        Assert.Equal(MenuPlaces.Folders | MenuPlaces.Background | MenuPlaces.Desktop | MenuPlaces.Drives, tool.Places);
    }

    [Fact]
    public void Scan_LeavesOutCommandsThatAreNotExtras()
    {
        using var hives = new Hives();
        hives.Sources = new() { FileTypes = () => new Dictionary<string, IReadOnlyList<string>> { ["App.File"] = [".app"], ["App.Named"] = [".named"] } };
        Hives.Command(hives.Machine, "App.File", "alpha", "Alpha");
        Hives.Command(hives.Machine, "App.File", "printto", "Print to");
        Hives.Command(hives.Machine, "App.File", "secret", "Secret", flags: "ProgrammaticAccessOnly");
        Hives.Command(hives.Machine, "App.File", "future", "Future", flags: "HideBasedOnVelocityId");
        Hives.Command(hives.Machine, "App.File", "zeta", "Zeta");
        Hives.Command(hives.Machine, "App.Named", "open", "Open");
        Hives.Command(hives.Machine, "App.Named", "play", "Play");
        Hives.Command(hives.Machine, "App.Named", "queue", "Queue");
        Hives.Set(hives.Machine, @"Software\Classes\App.Named\shell", "", "Play"); // Windows ignores the letter case.
        Hives.Command(hives.Machine, "Unrelated.Class", "extra", "Not shown for any file");

        var entries = hives.Scan().Entries;

        Assert.Equal(["Queue", "Zeta"], entries.Select(e => e.Name).Order());
        Assert.Equal([".app"], entries.Single(e => e.Name == "Zeta").Locations.Single().FileTypes);
    }

    [Fact]
    public void Scan_ChoosesTheSmallestSwitchThatWorks()
    {
        using var hives = new Hives();
        hives.Component(Vendor, "Vendor Shell Extension", @"C:\Missing\vendor.dll");
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);
        Hives.Handler(hives.Machine, "Directory", "Vendor", Vendor);
        Assert.All(hives.Find("Vendor").Locations, l => Assert.Equal(MenuSwitchKind.Handler, l.Switch!.Kind));

        // Explorer goes by the key name here, so covering its value would do nothing.
        Hives.Handler(hives.Machine, "Drive", Vendor, "");
        var vendor = hives.Find("Vendor");
        Assert.All(vendor.Locations, l => Assert.Equal(Component(Vendor), l.Switch));
        Assert.True(vendor.UsesBlockList && !vendor.HasPlaceSwitches && vendor.IsMissing);

        hives.Registry.Write(Component(Vendor), on: false, "Vendor");
        Assert.Equal(("Off", true), (hives.Find("Vendor").StatusLabel, hives.Find("Vendor").IsOurs));

        hives.Registry.Write(Component(Vendor), on: true, "Vendor");
        Hives.Set(hives.Machine, Blocked, Vendor, "");
        vendor = hives.Find("Vendor");
        Assert.Equal(("Off for all users", false), (vendor.StatusLabel, vendor.CanChange));
        Assert.NotNull(vendor.LockReason);
    }

    [Fact]
    public void Scan_LocksOnlyTheExplorerPartsThatNoSettingReaches()
    {
        using var hives = new Hives();
        hives.Component(Vendor, "Named part", Shell32);
        hives.Component(Other, "Fixed part", Shell32);
        Hives.Handler(hives.Machine, "*", "Named", Vendor);
        Hives.Handler(hives.Machine, "*", Other, "");
        Hives.Set(hives.User, Blocked, Vendor, "Explorer ignores this for its own parts");

        var (named, locked) = (hives.Find("Named part"), hives.Find("Fixed part"));

        Assert.Equal(("On", Handler("*", "Named")), (named.StatusLabel, named.Locations.Single().Switch));
        Assert.Equal(("Always on", false), (locked.StatusLabel, locked.CanChange));
        Assert.True(named.IsWindows && locked.IsWindows);
    }

    [Fact]
    public void Scan_ListsLeftoversSoTheyCanBeCleanedUp()
    {
        using var hives = new Hives();
        var clean = Hives.Dump(hives.User);
        Hives.Command(hives.Machine, "Gone.File", "Old", "Old command");
        Hives.Command(hives.Machine, "Gone.File", "open", "Open");
        Hives.Command(hives.Machine, @"Applications\gone.exe", "Older", "Older command");
        Hives.Command(hives.Machine, @"Applications\gone.exe", "open", "Open");
        Hives.Handler(hives.Machine, "*", "GoneTool", Vendor);
        hives.Registry.Write(Command("Gone.File", "Old"), on: false, "Old command");
        hives.Registry.Write(Command(@"Applications\gone.exe", "Older"), on: false, "Older command");
        hives.Registry.Write(Handler("*", "GoneTool"), on: false, "Gone");
        hives.Registry.Write(Component(Other), on: false, "Gone app");
        using (var classes = hives.Machine.OpenSubKey(@"Software\Classes", writable: true)!)
        {
            classes.DeleteSubKeyTree("Gone.File");
            classes.DeleteSubKeyTree("Applications");
            classes.DeleteSubKeyTree("*");
        }

        var entries = hives.Scan().Entries;

        Assert.Equal(["Gone app", "Gone Tool", "Old", "Older"], entries.Select(e => e.Name).Order());
        Assert.All(entries, e => Assert.True(e.IsMissing && e.IsOurs && e.CanChange && !e.IsOn));
        var requests = entries.SelectMany(e => e.Locations).Select(l => new MenuRequest(l.Switch!, "", l.IsOn, l.Target)).ToList();
        var change = new MenuController(new NullLogger(), new RegistrySystem(hives)).Set(requests, on: true);
        Assert.Equal((null, 4), (change.Error, change.Changed.Count));
        Assert.Empty(hives.Scan().Entries);
        Assert.Equal(clean, Hives.Dump(hives.User));
    }

    [Fact]
    public void MarksUnderASettingForAllUsers_AreStillRemoved()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "*", "Retired", "Retired");
        Hives.Command(hives.Machine, "*", "Replaced", "Replaced");
        hives.Component(Vendor, "Vendor", @"C:\Missing\vendor.dll");
        Hives.Handler(hives.Machine, "*", Vendor, "");
        var before = Hives.Dump(hives.User);
        MenuSwitch[] switches = [Command("*", "Retired"), Command("*", "Replaced"), Component(Vendor)];
        foreach (var target in switches) hives.Registry.Write(target, on: false, "Entry");
        Hives.Set(hives.Machine, @"Software\Classes\*\shell\Retired", "LegacyDisable", "");
        Hives.Set(hives.Machine, @"Software\Classes\*\shell\Replaced", "HideBasedOnVelocityId", 1);
        Hives.Set(hives.Machine, Blocked, Vendor, "");

        var entries = hives.Scan().Entries;
        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.True(e.IsOurs && e.CanChange && !e.IsOn));

        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));
        var change = controller.Set(switches.Select(s => new MenuRequest(s, "Entry")), on: true);
        Assert.Equal((MenuController.Overruled, 0, true), (change.Error, change.Changed.Count, change.RequiresRescan));
        Assert.Equal(before, Hives.Dump(hives.User));

        // Nothing of PowerDesk's is left, so another undo or restore has nothing to report.
        Assert.Null(controller.Set(switches.Select(s => new MenuRequest(s, "Entry")), on: true).Error);
        Assert.All(hives.Scan().Entries, e => Assert.False(e.IsOurs || e.CanChange));
    }

    [Fact]
    public void Scan_AddsAppPackagesAndResolvesTheirNames()
    {
        using var hives = new Hives();
        PackagedCommand App(string clsid, string type, string command, string app, bool windows = false) => new(clsid, type, command)
        {
            App = app, Publisher = "Contoso", PackageName = app + "_1.0", IsWindows = windows,
        };
        hives.Sources = new()
        {
            Apps = () => ([App(Vendor, "Directory", "Open", "Contoso Context Menu"), App(Vendor, ".TXT", "Open", "Contoso Context Menu"),
                App(Other, "*", "Inbox", "Inbox app", windows: true)], true),
        };

        var scan = hives.Scan();
        var contoso = scan.Entries.Single(e => e.Name == "Contoso");

        Assert.Empty(scan.Incomplete);
        Assert.Equal((MenuEntryKind.App, "Contoso", "Folders, .txt", false), (contoso.Kind, contoso.Publisher, contoso.PlacesLabel, contoso.IsMissing));
        Assert.Equal(Component(Vendor), contoso.Locations.Select(l => l.Switch).Distinct().Single());
        Assert.True(scan.Entries.Single(e => e.Name == "Inbox app").IsWindows);
    }

    [Fact]
    public void Scan_ReportsUnreadableSourcesAndListsTheRest()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "*", "Tool", "Tool");
        hives.Sources = new() { FileTypes = () => throw new IOException("Unavailable"), Apps = () => ([], false) };

        var scan = hives.Scan();

        Assert.Equal(["app packages", "file types"], scan.Incomplete.Order());
        Assert.Equal("Tool", Assert.Single(scan.Entries).Name);
    }

    /// <summary>The live rules for reading and writing, pointed at the throwaway hives.</summary>
    private sealed class RegistrySystem(Hives hives) : IMenuSystem
    {
        public int Notified;
        public Action<MenuKeyCopy>? BeforeDelete, BeforeRestore;
        public Action? BeforeWrite, BeforeForget;
        /// <summary>Reports success and does nothing, as Windows can when another tool protects a key.</summary>
        public string Ignores = "";
        public MenuScan Scan() => hives.Scan();
        public MenuSwitchState? Read(MenuSwitch target) => hives.Registry.Read(target);
        public void Write(MenuSwitch target, bool on, string name)
        {
            BeforeWrite?.Invoke();
            if (Ignores != nameof(Write)) hives.Registry.Write(target, on, name);
        }
        public MenuKeyCopy? Copy(bool forEveryone, string path) => hives.Registry.Copy(forEveryone, path);
        public void Delete(MenuKeyCopy copy)
        {
            BeforeDelete?.Invoke(copy);
            if (Ignores != nameof(Delete)) hives.Registry.Delete(copy);
        }
        public void Restore(MenuKeyCopy copy)
        {
            BeforeRestore?.Invoke(copy);
            if (Ignores != nameof(Restore)) hives.Registry.Restore(copy);
        }
        public void Forget(MenuKeyCopy copy)
        {
            BeforeForget?.Invoke();
            hives.Registry.Forget(copy);
        }
        public void NotifyChanged() => Notified++;
        public DateTime? ExplorerStarted => null;
        public void RestartExplorer() => throw new InvalidOperationException("Unexpected restart.");
    }

    [Fact]
    public void EveryEntry_TurnsOffAndBackOnWithoutChangingAnythingElse()
    {
        using var hives = new Hives();
        hives.Sources = new()
        {
            FileTypes = () => new Dictionary<string, IReadOnlyList<string>> { ["App.File"] = [".app"] },
            Apps = () => ([new(Other, "*", "Send") { App = "Sender", PackageName = "Sender" }], true),
        };
        Hives.Command(hives.Machine, "App.File", "edit", "Edit");
        Hives.Command(hives.Machine, "App.File", "open", "Open");
        Hives.Command(hives.User, "App.File", "extra", "Extra");
        Hives.Command(hives.Machine, "Directory", "Tool", "Tool");
        Hives.Command(hives.Machine, @"Directory\Background", "Tool", "Tool");
        hives.Component(Vendor, "Vendor", @"C:\Missing\vendor.dll");
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);
        Hives.Handler(hives.Machine, "Folder", "Vendor", Vendor);
        var (user, machine) = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));
        var system = new RegistrySystem(hives);
        var controller = new MenuController(new NullLogger(), system);

        var names = hives.Scan().Entries.Select(e => e.Name).ToList();
        Assert.Equal(["Edit", "Extra", "Sender", "Tool", "Vendor"], names.Order());
        foreach (var name in names)
        {
            Toggle(name, on: false);
            var off = hives.Find(name);
            Assert.True(!off.IsOn && off.IsOurs, name);
            Assert.All(hives.Scan().Entries.Where(e => e.Name != name), e => Assert.True(e.IsOn && !e.IsOurs, e.Name));
            Toggle(name, on: true);
            Assert.Equal(machine, Hives.Dump(hives.Machine));
        }

        Assert.Equal(names.Count * 2, system.Notified);
        Assert.Equal(user, Hives.Dump(hives.User));

        void Toggle(string name, bool on)
        {
            var requests = hives.Find(name).Locations.DistinctBy(l => l.Switch).Select(l => new MenuRequest(l.Switch!, name, l.IsOn, l.Target));
            var change = controller.Set(requests, on);
            Assert.Null(change.Error);
            Assert.False(change.RequiresRescan);
        }
    }

    // ------------------------------------------------------------------ what counts as missing

    private const string Tool = @"C:\Missing\tool.exe";
    private static readonly string Here = Environment.ProcessPath!;
    private static string UnusedDrive => "DEFGHIJKLMNOPQRSTUVWXYZ".Select(c => $"{c}:").Last(d => !Environment.GetLogicalDrives().Contains(d + @"\"));

    [Theory]
    [InlineData("\"C:\\Missing\\tool.exe\" \"%1\"", true)]
    [InlineData("C:\\Missing\\My tools\\tool.exe %1", true)]
    [InlineData("rundll32.exe \"C:\\Missing\\tool.dll\",Run %1", true)]
    [InlineData("\"{here}\" \"%1\"", false)]
    // Each of these can still run something, or does not say where to look.
    [InlineData("C:\\Missing\\My tools\\tool %1", false)]
    [InlineData("\"%1\" %*", false)]
    [InlineData("tool-from-another-folder.exe \"%1\"", false)]
    [InlineData("%NoSuchVariable%\\tool.exe \"%1\"", false)]
    [InlineData("C:\\Tools\\%NoSuchVariable%\\tool.exe \"%1\"", false)]
    [InlineData("\"\\\\server\\share\\tool.exe\" \"%1\"", false)]
    [InlineData("\"//./C:/Missing/tool.exe\" \"%1\"", false)]
    [InlineData("cmd.exe /c \"C:\\Missing\\tool.bat\"", false)]
    [InlineData("%SystemRoot%\\System32\\cmd /c C:\\Missing\\tool.bat", false)]
    public void Missing_NeedsAFileThatIsCertainToBeGone(string command, bool missing)
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "*", "Tool", "Tool", command.Replace("{here}", Here));

        var tool = hives.Find("Tool");

        Assert.Equal((missing, missing ? "Missing" : ""), (tool.IsMissing, tool.Flag));
        Assert.Equal(missing, tool.MissingFile.Length > 0);
    }

    // Without quotes, Windows tries each space as the end of the path. It also adds ".exe" to a name that has none.
    [Theory]
    [InlineData("{dir}\\Node.js tools\\app.exe \"%1\"", @"Node.js tools\app.exe", true)]
    [InlineData("{dir}\\node run.js \"%1\"", "node.exe", true)]
    [InlineData("{dir}\\tool.v2 --open \"%1\"", "tool.v2.exe", true)]
    [InlineData("\"{dir}\\tool.v2\" --open \"%1\"", "tool.v2.exe", true)]
    [InlineData("\"{dir}\\tool v2.exe\" --open \"%1\"", "tool.exe", false)]
    [InlineData("rundll32.exe {dir}\\v2.0 beta\\menu.dll,Run \"%1\"", @"v2.0 beta\menu.dll", true)]
    public void Missing_ReadsACommandLineInEveryWayThatWindowsDoes(string command, string program, bool runs)
    {
        using var hives = new Hives();
        command = command.Replace("{dir}", hives.Folder);
        Hives.Command(hives.Machine, "*", "Tool", "Tool", command);
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);
        Hives.Set(hives.Machine, $@"Software\Classes\CLSID\{Vendor}\LocalServer32", "", command);
        var file = new FileInfo(Path.Combine(hives.Folder, program));
        file.Directory!.Create();
        file.Create().Dispose();

        Assert.Equal([!runs, !runs], hives.Scan().Entries.Select(e => e.IsMissing));
        file.Delete();
        Assert.Equal([true, true], hives.Scan().Entries.Select(e => e.IsMissing));
    }

    [Theory]
    [InlineData(true, @"%LOCALAPPDATA%\No such folder\tool.exe", false)] // Every user has a folder of their own there.
    [InlineData(true, @"{local}\No such folder\tool.exe", true)]
    [InlineData(false, @"%LOCALAPPDATA%\No such folder\tool.exe", true)]
    [InlineData(true, @"%ProgramFiles%\No such folder\tool.exe", true)]
    public void Missing_ConsidersTheFoldersOfOtherUsers(bool forEveryone, string file, bool missing)
    {
        using var hives = new Hives();
        file = file.Replace("{local}", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var hive = forEveryone ? hives.Machine : hives.User;
        Hives.Command(hive, "*", "Tool", "Tool", $"\"{file}\" \"%1\"");
        Hives.Handler(hive, "*", "Vendor", Vendor);
        Hives.Set(hive, $@"Software\Classes\CLSID\{Vendor}\InprocServer32", "", file);

        Assert.Equal([missing, missing], hives.Scan().Entries.Select(e => e.IsMissing));
    }

    [Fact]
    public void Missing_IsNotCertainWhileADriveIsAway()
    {
        using var hives = new Hives();
        var drive = UnusedDrive;
        Hives.Command(hives.Machine, "*", "Tool", "Tool", $"\"{drive.ToLowerInvariant()}\\Tools\\tool.exe\" \"%1\"");
        hives.Component(Vendor, "Vendor", $@"{drive}\Tools\menu.dll");
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);

        Assert.Equal([(false, drive, ""), (false, drive, "")], hives.Scan().Entries.Select(e => (e.IsMissing, e.MissingDrive, e.MissingFile)));

        Hives.Set(hives.Machine, @"Software\Classes\*\shell\Tool\command", "DelegateExecute", Other);
        hives.Component(Other, "Runner", Here);
        Assert.Null(hives.Find("Tool").MissingDrive); // This runs without the drive.
    }

    [Fact]
    public void Missing_IsNotCertainBehindALinkThatLeadsNowhere()
    {
        using var hives = new Hives();
        var link = Path.Combine(hives.Folder, "link");
        var target = Directory.CreateDirectory(Path.Combine(hives.Folder, "target"));
        using (var cmd = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target.FullName}\"")
            { CreateNoWindow = true, RedirectStandardOutput = true })!) cmd.WaitForExit();
        Hives.Command(hives.Machine, "*", "Tool", "Tool", $"\"{link}\\Tools\\tool.exe\" \"%1\"");
        hives.Component(Vendor, "Vendor", $@"{link}\menu.dll");
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);

        try
        {
            Assert.Equal([true, true], hives.Scan().Entries.Select(e => e.IsMissing));
            target.Delete(); // As when the link leads to a drive that is away.
            Assert.Equal([(false, ""), (false, "")], hives.Scan().Entries.Select(e => (e.IsMissing, e.Flag)));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Missing_CountsEveryWayToRunACommand()
    {
        using var hives = new Hives();
        hives.Component(Vendor, "Runner", Here);
        hives.Component(Other, "Gone runner", @"C:\Missing\runner.dll");
        void Verb(string name, string? command, string? value = null, string? data = null, string path = "")
        {
            if (command is not null) Hives.Command(hives.Machine, "*", name, name, command);
            if (value is not null) Hives.Set(hives.Machine, $@"Software\Classes\*\shell\{name}{path}", value, data!);
        }
        Verb("Icon gone", $"\"{Here}\" \"%1\"", "Icon", Tool);
        Verb("Only icon gone", null, "Icon", Tool);
        Verb("Submenu", null, "SubCommands", "");
        Verb("Submenu over a command", Tool, "SubCommands", "");
        Verb("Submenu from elsewhere", Tool, "ExtendedSubCommandsKey", "Vendor.Menu");
        Verb("Installed on demand", Tool, "command", "Windows Installer reference", @"\command");
        Verb("Dropped on", Tool, "Clsid", Other, @"\DropTarget");
        Hives.Command(hives.Machine, "Folder", "Dropped on", "Dropped on", Tool); // Gone here, but the same entry still works on files.
        Verb("Run by component", Tool, "DelegateExecute", Vendor, @"\command");
        Verb("Program and component gone", Tool, "DelegateExecute", Other, @"\command");
        Verb("Component gone", null, "ExplorerCommandHandler", Other);
        Verb("Never registered", null, "ExplorerCommandHandler", "{99999999-2222-3333-4444-555555555555}");

        var missing = hives.Scan().Entries.Where(e => e.IsMissing).ToDictionary(e => e.Name, e => e.MissingFile);

        Assert.Equal(["Component gone", "Never registered", "Program and component gone"], missing.Keys.Order());
        Assert.Equal((@"C:\Missing\runner.dll", "", Tool),
            (missing["Component gone"], missing["Never registered"], missing["Program and component gone"]));
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(@"C:\Missing\menu.dll", null, true)]
    [InlineData(@"C:\Missing\menu.dll", @"C:\Missing\menu32.dll", true)]
    [InlineData(null, @"C:\Missing\menu32.dll", true)]
    [InlineData("{here}", null, false)]
    [InlineData(@"C:\Missing\menu.dll", "{here}", false)]
    [InlineData(null, @"%SystemRoot%\System32\no-such-extension.dll", false)] // 32-bit programs find another folder there.
    [InlineData("", null, false)]
    public void Missing_LooksAtBothRegistrationsOfAnExtension(string? file, string? file32, bool missing)
    {
        using var hives = new Hives();
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);
        foreach (var (path, value) in new[] { ("CLSID", file), (@"WOW6432Node\CLSID", file32) })
            if (value is not null)
                Hives.Set(hives.Machine, $@"Software\Classes\{path}\{Vendor}" + (value.Length > 0 ? @"\InprocServer32" : ""), "", value.Replace("{here}", Here));

        Assert.Equal(missing, Assert.Single(hives.Scan().Entries).IsMissing);

        Hives.Set(hives.Machine, $@"Software\Classes\PackagedCom\ClassIndex\{Vendor}", "", "An app package supplies it");
        if (file is null && file32 is null) Assert.False(Assert.Single(hives.Scan().Entries).IsMissing);
    }

    [Theory]
    [InlineData("InprocServer32", @"C:\Missing\menu.dll", "LocalServer32", "{here}", false)]
    [InlineData("InprocServer32", "{here}", "LocalServer32", Tool, false)]
    [InlineData("InprocServer32", @"C:\Missing\menu.dll", "LocalServer32", Tool, true)]
    [InlineData("InprocServer32", "no-such-library.dll", null, null, false)] // Windows looks for it in more folders than PowerDesk does.
    [InlineData("InprocServer32", "shell32.dll", null, null, false)]
    public void Missing_CountsEveryWayToRunAComponent(string kind, string file, string? otherKind, string? otherFile, bool missing)
    {
        using var hives = new Hives();
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);
        foreach (var (name, value) in new[] { (kind, file), (otherKind, otherFile) })
            if (name is not null) Hives.Set(hives.Machine, $@"Software\Classes\CLSID\{Vendor}\{name}", "", value!.Replace("{here}", Here));

        var vendor = Assert.Single(hives.Scan().Entries);

        Assert.Equal(missing, vendor.IsMissing);
        if (file == "shell32.dll") Assert.Equal((Shell32, true), (vendor.Program, vendor.IsWindows));
        // Windows Installer can fetch the file again when the component is used.
        Hives.Set(hives.Machine, $@"Software\Classes\CLSID\{Vendor}\{kind}", kind, new[] { "Windows Installer reference" });
        Assert.False(Assert.Single(hives.Scan().Entries).IsMissing);
    }

    [Fact]
    public void Missing_IsNeverGuessedFromAComponentThatCannotBeRead()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "*", "Tool", "Tool", Tool);
        Hives.Set(hives.Machine, @"Software\Classes\*\shell\Tool\command", "DelegateExecute", Vendor);
        Hives.Set(hives.Machine, @"Software\Classes\WOW6432Node\CLSID", "", "");
        Assert.True(hives.Find("Tool").IsMissing);
        Hives.Unreadable(hives.Machine, $@"Software\Classes\WOW6432Node\CLSID\{Vendor}");

        var tool = hives.Find("Tool");

        Assert.Equal((false, "Files"), (tool.IsMissing, tool.PlacesLabel));
    }

    [Fact]
    public void Missing_IsNeverGuessedFromAFolderThatCannotBeRead()
    {
        using var hives = new Hives();
        var folder = Directory.CreateDirectory(Path.Combine(hives.Folder, "Private"));
        var file = new FileInfo(Path.Combine(folder.FullName, "tool.exe"));
        file.Create().Dispose();
        Hives.Command(hives.Machine, "*", "Tool", "Tool", $"\"{file.FullName}\" \"%1\"");
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.Read, AccessControlType.Deny);
        try
        {
            Deny(true);
            Assert.False(File.Exists(file.FullName)); // Which is why the scan has to ask Windows for the reason.
            Assert.False(hives.Find("Tool").IsMissing);
        }
        finally { Deny(false); }

        file.Delete();
        Assert.True(hives.Find("Tool").IsMissing);

        void Deny(bool on)
        {
            var (fileRules, folderRules) = (file.GetAccessControl(), folder.GetAccessControl());
            foreach (var rules in new FileSystemSecurity[] { fileRules, folderRules })
                if (on) rules.AddAccessRule(deny);
                else rules.RemoveAccessRule(deny);
            file.SetAccessControl(fileRules);
            folder.SetAccessControl(folderRules);
        }
    }

    // ------------------------------------------------------------------ deleting

    private static MenuChange Delete(MenuController controller, params MenuEntry[] entries)
    {
        var change = new MenuChange();
        controller.Delete(controller.Prepare(entries, change), change);
        return change;
    }

    private static MenuChange PutBack(MenuController controller, MenuChange deletion) =>
        controller.PutBack(deletion.Keys, deletion.Changed.Select(s => new MenuRequest(s, "Entry")));

    private static string Entry(string name) => $@"Software\Classes\Directory\shell\{name}";

    [Fact]
    public void Delete_CanBeUndoneDownToTheLastByte()
    {
        using var hives = new Hives();
        foreach (var hive in new[] { hives.User, hives.Machine })
        {
            Hives.Command(hive, "Directory", "Tool", "&Tool", Tool);
            Hives.Command(hive, "Directory", "Neighbour", "Neighbour");
            using (var key = hive.OpenSubKey(Entry("Tool"), writable: true)!)
            {
                key.SetValue("Icon", @"%ProgramFiles%\Tool\tool.exe", RegistryValueKind.ExpandString);
                key.SetValue("Position", 7, RegistryValueKind.DWord);
                key.SetValue("Big", long.MaxValue, RegistryValueKind.QWord);
                key.SetValue("Several", new[] { "one", "", "three" }, RegistryValueKind.MultiString);
                key.SetValue("NoDefault\n odd name", Array.Empty<byte>(), RegistryValueKind.Binary);
            }
            // Installers write these too, and .NET reads or writes each of them differently.
            Hives.SetRaw(hive, Entry("Tool"), "Unterminated", 1, 0x41, 0x00, 0x42, 0x00);
            Hives.SetRaw(hive, Entry("Tool"), "Half a character", 1, 0x41, 0x00, 0x42);
            Hives.SetRaw(hive, Entry("Tool"), "Ends twice", 1, 0x41, 0x00, 0x00, 0x00, 0x00, 0x00);
            Hives.SetRaw(hive, Entry("Tool"), "Short number", 4, 0x01);
            Hives.SetRaw(hive, Entry("Tool"), "Empty text", 2);
            Hives.SetRaw(hive, Entry("Tool"), "No type", 0, 0x01, 0x02);
            Hives.SetRaw(hive, Entry("Tool"), "Own type", 0x1234, 0x03);
            Hives.Set(hive, Entry("Tool") + @"\shell\Nested\command", "", "tool.exe /nested");
            hive.CreateSubKey(Entry("Tool") + @"\Empty").Dispose();
        }
        var (user, machine) = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));
        var system = new RegistrySystem(hives);
        var controller = new MenuController(new NullLogger(), system);

        var deletion = Delete(controller, hives.Find("Tool"));

        Assert.Equal((null, 2, 1), (deletion.Error, deletion.Keys.Count, system.Notified));
        Assert.All(new[] { hives.User, hives.Machine }, hive =>
            Assert.Equal((false, true), (Hives.Exists(hive, Entry("Tool")), Hives.Exists(hive, Entry(@"Neighbour\command")))));
        Assert.DoesNotContain(hives.Scan().Entries, e => e.Name == "Tool");

        Assert.Equal((null, 2), (PutBack(controller, deletion).Error, deletion.Keys.Count));
        Assert.Equal(user, Hives.Dump(hives.User));
        Assert.Equal(machine, Hives.Dump(hives.Machine));
    }

    [Fact]
    public void Delete_CoversEveryPlaceWithItsMarksAndNothingElse()
    {
        using var hives = new Hives();
        var clean = Hives.Dump(hives.User);
        foreach (var cls in new[] { "Directory", @"Directory\Background", "App.File" }) Hives.Command(hives.Machine, cls, "Tool", "Tool", Tool);
        Hives.Command(hives.User, "Drive", "Tool", "Tool", Tool);
        hives.Component(Vendor, "Vendor", @"C:\Missing\vendor.dll");
        Hives.Handler(hives.Machine, "*", "Vendor", Vendor);
        Hives.Handler(hives.Machine, "Folder", "Vendor", Vendor);
        hives.Sources = new() { FileTypes = () => new Dictionary<string, IReadOnlyList<string>> { ["App.File"] = [".app"] } };
        hives.Registry.Write(Command("Directory", "Tool"), on: false, "Tool");
        hives.Registry.Write(Command("App.File", "Tool"), on: false, "Tool");
        hives.Registry.Write(Handler("Folder", "Vendor"), on: false, "Vendor");
        var (user, machine) = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));
        var order = new List<bool>();
        var system = new RegistrySystem(hives) { BeforeDelete = key => order.Add(key.ForEveryone), BeforeRestore = key => order.Add(key.ForEveryone) };
        var controller = new MenuController(new NullLogger(), system);
        Assert.All(hives.Scan().Entries, e => Assert.True(e.IsMissing && e.ForEveryone && e.KeepReason is null));

        var deletion = Delete(controller, hives.Find("Vendor"));
        Assert.Equal([true, true, false], order); // As long as the entry is there, so is the mark that hides it.
        Assert.Null(PutBack(controller, deletion).Error);
        Assert.Equal([true, true, false, false, true, true], order);

        deletion = Delete(controller, hives.Scan().Entries.ToArray());

        Assert.Equal((null, 9), (deletion.Error, deletion.Keys.Count));
        Assert.Empty(hives.Scan().Entries);
        Assert.Equal(clean, Hives.Dump(hives.User));
        Assert.True(Hives.Exists(hives.Machine, $@"Software\Classes\CLSID\{Vendor}")); // Other features can use it.

        Assert.Null(PutBack(controller, deletion).Error);
        Assert.Equal(user, Hives.Dump(hives.User));
        Assert.Equal(machine, Hives.Dump(hives.Machine));
    }

    [Fact]
    public void Delete_LeavesWhatTheUsersOwnCommandReplaced()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "Directory", "Tool", "Tool", $"\"{Here}\" \"%1\"");
        Hives.Command(hives.User, "Directory", "Tool", "Tool", Tool);
        var machine = Hives.Dump(hives.Machine);
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));
        var mine = hives.Find("Tool");
        Assert.Equal((true, false, @"HKCU\Software\Classes\Directory\shell\Tool"), (mine.IsMissing, mine.ForEveryone, mine.RegistryPaths));

        Assert.Null(Delete(controller, mine).Error);

        Assert.Equal(machine, Hives.Dump(hives.Machine));
        Assert.Equal((false, true), (hives.Find("Tool").IsMissing, hives.Find("Tool").ForEveryone)); // It shows again, as in Explorer.
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_TakesPowerDesksBlockAndLeavesAnotherTools(bool ours)
    {
        using var hives = new Hives();
        hives.Component(Vendor, "Vendor", @"C:\Missing\vendor.dll");
        Hives.Handler(hives.Machine, "*", Vendor, ""); // Explorer goes by the key name, so only the block list can hide it.
        if (ours) hives.Registry.Write(Component(Vendor), on: false, "Vendor");
        else Hives.Set(hives.User, Blocked, Vendor, "Blocked by hand");
        var (user, machine) = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));
        var system = new RegistrySystem(hives) { BeforeWrite = () => throw new UnauthorizedAccessException("Secret detail") };
        var controller = new MenuController(new NullLogger(), system);
        if (ours)
        {
            var refused = Delete(controller, hives.Find("Vendor")); // Its key was already gone when the block turned out to stay.
            Assert.Equal((MenuController.Kept, true), (refused.Error, refused.IsEmpty));
            Assert.Equal((user, machine), (Hives.Dump(hives.User), Hives.Dump(hives.Machine)));
        }
        system.BeforeWrite = null;

        var deletion = Delete(controller, hives.Find("Vendor"));

        Assert.Equal((null, 1, ours ? 1 : 0), (deletion.Error, deletion.Keys.Count, deletion.Changed.Count));
        Assert.Empty(hives.Scan().Entries); // A block left behind would be listed as no longer installed.
        Assert.Equal(!ours, hives.Registry.BlockedForUser().ContainsKey(Vendor));

        Assert.Null(PutBack(controller, deletion).Error);
        Assert.Equal(user, Hives.Dump(hives.User));
        Assert.Equal(machine, Hives.Dump(hives.Machine));
    }

    [Fact]
    public void Delete_ClearsWhatAnUninstalledAppLeftBehind()
    {
        using var hives = new Hives();
        var clean = Hives.Dump(hives.User);
        Hives.Command(hives.Machine, "*", "Old", "Old");
        Hives.Handler(hives.Machine, "*", "Older", Vendor);
        hives.Registry.Write(Command("*", "Old"), on: false, "Old");
        hives.Registry.Write(Handler("*", "Older"), on: false, "Older");
        hives.Registry.Write(Component(Other), on: false, "Oldest");
        using (var classes = hives.Machine.OpenSubKey(@"Software\Classes", writable: true)!) classes.DeleteSubKeyTree("*");
        var before = Hives.Dump(hives.User);
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));
        var entries = hives.Scan().Entries;
        Assert.Equal(["Old", "Older", "Oldest"], entries.Select(e => e.Name).Order());
        Assert.All(entries, e => Assert.Equal((true, "", false), (e.IsMissing, e.MissingFile, e.ForEveryone)));

        var deletion = Delete(controller, entries.ToArray());

        Assert.Equal((null, clean), (deletion.Error, Hives.Dump(hives.User)));
        Assert.Null(PutBack(controller, deletion).Error);
        Assert.Equal(before, Hives.Dump(hives.User));
    }

    [Fact]
    public void Delete_KeepsWindowsAppsAndCommandsThatOpenFiles()
    {
        using var hives = new Hives();
        hives.Component(Vendor, "Named part", Shell32);
        Hives.Handler(hives.Machine, "*", "Named", Vendor);
        Hives.Handler(hives.User, "*", "Sender", Other); // The package registers it as well.
        hives.Sources = new()
        {
            FileTypes = () => new Dictionary<string, IReadOnlyList<string>> { ["App.File"] = [".app"], ["Gone.File"] = [".gone"] },
            Apps = () => ([new(Other, "*", "Send") { App = "Sender", PackageName = "Sender" }], true),
        };
        Hives.Command(hives.Machine, "App.File", "open", "Open", $"\"{Here}\" \"%1\"");
        Hives.Command(hives.Machine, "Gone.File", "open", "Open", Tool);
        foreach (var cls in new[] { "App.File", "Gone.File" }) hives.Registry.Write(Command(cls, "open"), on: false, "Open");
        var before = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));

        var kept = hives.Scan().Entries.Where(e => e.KeepReason is not null).ToList();

        Assert.Equal(["it belongs to an app package", "it comes with Windows", "other apps use it to open files"], kept.Select(e => e.KeepReason).Order());
        Assert.All(kept, e => Assert.False(e.IsMissing));
        Assert.True(hives.Scan().Entries.Except(kept).Single(e => e.MissingFile == Tool).IsMissing); // Nothing opens these any more.
        var change = Delete(controller, [.. kept]); // The page never asks for this, but nothing may depend on that.
        Assert.Equal(($"{kept[0].Name}: {MenuController.Stale}", true), (change.Error, change.IsEmpty));
        Assert.Equal(before, (Hives.Dump(hives.User), Hives.Dump(hives.Machine)));
    }

    [Fact]
    public void Delete_KeepsAnExtensionOfWindowsThatTheUserAddedToMorePlaces()
    {
        using var hives = new Hives();
        hives.Component(Vendor, "Part of Windows", Shell32);
        hives.Component(Other, "Added by hand", Shell32);
        Hives.Handler(hives.Machine, "Folder", "Part", Vendor);
        foreach (var clsid in new[] { Vendor, Other }) Hives.Handler(hives.User, "*", clsid, "");

        var (part, added) = (hives.Find("Part of Windows"), hives.Find("Added by hand"));

        Assert.Equal((false, "it comes with Windows"), (part.IsWindows, part.KeepReason));
        Assert.Equal((false, null), (added.IsWindows, added.KeepReason));
    }

    [Fact]
    public void Delete_KeepsWhatAnAppPackageRegistered()
    {
        using var hives = new Hives();
        hives.Sources = new()
        {
            FileTypes = () => new Dictionary<string, IReadOnlyList<string>> { ["AppXTest"] = [".app"] },
            Apps = () => ([], false), // So nothing but the registry tells that these are apps.
        };
        Hives.Command(hives.User, "AppXTest", "open", "Open", Tool);
        Hives.Command(hives.User, "AppXTest", "edit", "Edit", Tool);
        Hives.Set(hives.User, @"Software\Classes\AppXTest\shell\edit", "PackageId", "Contoso_1.0");
        Hives.Handler(hives.Machine, "*", "Listed", Vendor);
        hives.Registry.Write(Component(Other), on: false, "Blocked");
        foreach (var clsid in new[] { Vendor, Other })
        {
            Hives.Set(hives.Machine, $@"Software\Classes\PackagedCom\ClassIndex\{clsid}", "", "");
            foreach (var classes in new[] { "", @"WOW6432Node\" }) // An older version left these. Windows uses the package instead.
                Hives.Set(hives.Machine, $@"Software\Classes\{classes}CLSID\{clsid}\InprocServer32", "", @"C:\Missing\older-version.dll");
        }

        var entries = hives.Scan().Entries.OrderBy(e => e.Name).ToList();

        Assert.Equal(["Blocked", "Edit", "Listed"], entries.Select(e => e.Name));
        Assert.All(entries, e => Assert.Equal((false, "it belongs to an app package"), (e.IsMissing, e.KeepReason)));
        Assert.Equal((MenuEntryKind.App, "Unknown", true), (entries[0].Kind, entries[0].PlacesLabel, entries[0].IsOurs));
    }

    [Fact]
    public void Delete_BelievesOnlyWhatItReadsBack()
    {
        using var hives = new Hives();
        hives.Component(Vendor, "Vendor", @"C:\Missing\vendor.dll");
        Hives.Handler(hives.Machine, "*", Vendor, "");
        hives.Registry.Write(Component(Vendor), on: false, "Vendor");
        var before = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));
        var system = new RegistrySystem(hives);
        var controller = new MenuController(new NullLogger(), system);

        foreach (var ignored in new[] { nameof(system.Delete), nameof(system.Write) }) // The key, then the block.
        {
            system.Ignores = ignored;
            var refused = Delete(controller, hives.Find("Vendor"));
            Assert.Equal((ignored, MenuController.Unverified, true), (ignored, refused.Error, refused.IsEmpty));
            Assert.Equal(before, (Hives.Dump(hives.User), Hives.Dump(hives.Machine)));
        }

        system.Ignores = "";
        var deletion = Delete(controller, hives.Find("Vendor"));
        Assert.Null(deletion.Error);
        system.Ignores = nameof(system.Restore);
        var change = PutBack(controller, deletion);
        Assert.Equal((MenuController.Unverified, 0), (change.Error, change.Keys.Count));
    }

    [Theory]
    [InlineData("the app is back")]
    [InlineData("another command")]
    [InlineData("another place")]
    [InlineData("for every user now")]
    [InlineData("gone")]
    [InlineData("changed while asking")]
    [InlineData("added while asking")]
    [InlineData("half gone while asking")]
    public void Delete_RefusesAnEntryThatIsNoLongerWhatTheListShows(string what)
    {
        using var hives = new Hives();
        var program = Path.Combine(hives.Folder, "tool.exe");
        Hives.Command(hives.User, "Directory", "Tool", "Tool", $"\"{program}\" \"%1\"");
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));
        var listed = hives.Find("Tool");
        Assert.True(listed.IsMissing);
        if (what == "the app is back") File.Create(program).Dispose();
        if (what == "another command") Hives.Set(hives.User, Entry(@"Tool\command"), "", $"\"{program}\" --new \"%1\"");
        if (what == "another place") Hives.Command(hives.User, "Drive", "Tool", "Tool", $"\"{program}\" \"%1\"");
        if (what == "for every user now") Hives.Command(hives.Machine, "Directory", "Tool", "Tool", $"\"{program}\" \"%1\"");
        if (what == "gone") hives.User.DeleteSubKeyTree(Entry("Tool"));

        var change = new MenuChange();
        var removals = controller.Prepare([listed], change);
        if (what == "changed while asking") Hives.Set(hives.User, Entry("Tool"), "Icon", "new.ico");
        if (what == "added while asking") hives.User.CreateSubKey(Entry(@"Tool\DropTarget")).Dispose();
        if (what == "half gone while asking") hives.User.DeleteSubKey(Entry(@"Tool\command")); // Its uninstaller is at work.
        var before = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));
        var deleted = controller.Delete(removals, change);

        Assert.Equal((MenuController.Stale, true, true, 0), (change.Error, change.IsEmpty, change.RequiresRescan, deleted.Count));
        Assert.Equal(before, (Hives.Dump(hives.User), Hives.Dump(hives.Machine)));
    }

    [Fact]
    public void Delete_RecognizesAnEntryWhosePathIsNowSpelledDifferently()
    {
        using var hives = new Hives();
        Hives.Command(hives.User, "Directory", "First", "First", Tool.ToUpperInvariant());
        Hives.Command(hives.User, "Directory", "Second", "Second", Tool);
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));
        var listed = hives.Find("Second");

        Assert.Null(Delete(controller, hives.Find("First")).Error);

        // A scan shows a path the way the first command spells it, and that command is gone now.
        Assert.Equal((Tool.ToUpperInvariant(), Tool), (listed.Program, hives.Find("Second").Program));
        Assert.Equal(listed.Id, hives.Find("Second").Id);
        Assert.Null(Delete(controller, listed).Error);
        Assert.Empty(hives.Scan().Entries);
    }

    [Fact]
    public void Delete_WorksRightAfterASwitchThatTheListAlreadyShows()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "Directory", "Tool", "Tool", Tool);
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));
        var listed = hives.Find("Tool"); // Turning it off adds a key of the user's that this row knows nothing about.
        Assert.Null(controller.Set([new(Command("Directory", "Tool"), "Tool", true, listed.Locations.Single().Target)], on: false).Error);
        var user = Hives.Dump(hives.User);

        var deletion = Delete(controller, listed);

        Assert.Equal((null, 2), (deletion.Error, deletion.Keys.Count));
        Assert.Empty(hives.Scan().Entries);
        Assert.Null(PutBack(controller, deletion).Error);
        Assert.Equal(user, Hives.Dump(hives.User));
    }

    [Fact]
    public void Delete_PutsAnEntryBackWhenWindowsRefusesPartOfIt()
    {
        using var hives = new Hives();
        foreach (var cls in new[] { "Directory", "Drive", "Folder" }) Hives.Command(hives.Machine, cls, "Tool", "Tool", Tool);
        Hives.Command(hives.User, "*", "Easy", "Easy", Tool);
        hives.Registry.Write(Command("Directory", "Tool"), on: false, "Tool");
        var machine = Hives.Dump(hives.Machine);
        var system = new RegistrySystem(hives)
        {
            BeforeDelete = key => { if (key.Path == @"Folder\shell\Tool") throw new UnauthorizedAccessException("Secret detail"); },
        };
        var controller = new MenuController(new NullLogger(), system);

        var change = Delete(controller, hives.Find("Tool"), hives.Find("Easy"));

        Assert.Equal($"Tool: {MenuController.Kept}", change.Error);
        Assert.Equal([@"*\shell\Easy"], change.Keys.Select(k => k.Path)); // The other entry does not have to wait for this one.
        Assert.Equal(machine, Hives.Dump(hives.Machine));
        Assert.Equal(("Partly on", 1), (hives.Find("Tool").StatusLabel, hives.Scan().Entries.Count));

        // If even that fails, undo still has the copy.
        system.BeforeRestore = _ => throw new IOException("Unavailable");
        change = new MenuChange();
        var deleted = controller.Delete(controller.Prepare([hives.Find("Tool")], change), change);
        Assert.Equal((MenuController.Broken, "Tool"), (change.Error, deleted.Single().Name));
        var gone = new[] { "Directory", "Drive", "Folder" }.Select(cls => $@"{cls}\shell\Tool").Where(path => hives.Registry.Copy(true, path) is null);
        Assert.NotEmpty(change.Keys);
        Assert.Equal(gone.Order(), change.Keys.Select(k => k.Path).Order());
        system.BeforeRestore = null;
        Assert.Null(PutBack(controller, change).Error);
        Assert.Equal(machine, Hives.Dump(hives.Machine));
        Assert.Equal("Partly on", hives.Find("Tool").StatusLabel);
    }

    [Fact]
    public void Delete_StopsWhenPartOfTheEntryCannotBeCopied()
    {
        using var hives = new Hives();
        Hives.Command(hives.User, "Directory", "Tool", "Tool", Tool);
        Hives.Unreadable(hives.User, Entry(@"Tool\Private"));
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));

        var change = Delete(controller, hives.Find("Tool"));

        Assert.Equal((true, true), (change.IsEmpty, change.Error?.Contains("still there")));
        Assert.True(hives.Find("Tool").IsMissing);
    }

    [Fact]
    public void Delete_StopsWhenUndoWouldNotRecognizeTheCopy()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "Directory", "Tool", "Tool", Tool);
        Hives.Unreadable(hives.Machine, @"Software\PowerDesk");
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));

        var change = Delete(controller, hives.Find("Tool"));

        Assert.Equal((true, MenuController.Kept), (change.IsEmpty, change.Error));
        Assert.True(hives.Find("Tool").IsMissing);
    }

    [Fact]
    public void Delete_LosesNothingWhenAnotherProgramAddsToTheEntryAtThatMoment()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "Directory", "Tool", "Tool", Tool);
        var before = Hives.Dump(hives.Machine);
        var system = new RegistrySystem(hives) { BeforeDelete = _ => Hives.Set(hives.Machine, Entry(@"Tool\New"), "", "") };
        var controller = new MenuController(new NullLogger(), system);

        var change = Delete(controller, hives.Find("Tool"));

        Assert.Equal((true, false), (change.IsEmpty, change.Error is null)); // The command under it was gone for a moment.
        hives.Machine.DeleteSubKey(Entry(@"Tool\New"));
        Assert.Equal(before, Hives.Dump(hives.Machine));

        // A newer version of what was copied stays as it is. The history keeps the copy.
        system.BeforeDelete += _ => Hives.Set(hives.Machine, Entry("Tool"), "", "Newer tool");
        change = Delete(controller, hives.Find("Tool"));
        Assert.Equal((MenuController.Broken, 1), (change.Error, change.Keys.Count));
        Assert.True(PutBack(controller, change).KeptNewer);
    }

    [Fact]
    public void PutBack_NeverOverwritesANewerRegistration()
    {
        using var hives = new Hives();
        foreach (var name in new[] { "Same", "Part", "Newer" }) Hives.Command(hives.Machine, "Directory", name, name, Tool);
        hives.Registry.Write(Command("Directory", "Newer"), on: false, "Newer");
        var (user, machine) = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));
        var deletion = Delete(controller, [.. hives.Scan().Entries]);
        Assert.Equal(4, deletion.Keys.Count);

        Hives.Command(hives.Machine, "Directory", "Same", "Same", Tool);
        Hives.Set(hives.Machine, Entry("Part"), "", "Part"); // As if the last attempt had stopped halfway.
        Hives.Command(hives.Machine, "Directory", "Newer", "Newer", @"C:\Missing\version 2.exe");
        var change = PutBack(controller, deletion);

        Assert.Equal((null, 3, true), (change.Error, change.Keys.Count, change.KeptNewer));
        Assert.Equal(user, Hives.Dump(hives.User)); // It was off before, so the new version starts out off as well.
        Assert.Equal(@"C:\Missing\version 2.exe", hives.Registry.ReadCommand("Directory", "Newer")!.CommandLine);
        hives.Machine.DeleteSubKeyTree(Entry("Newer"));
        Assert.False(PutBack(controller, deletion).KeptNewer);
        Assert.Equal(machine, Hives.Dump(hives.Machine));
    }

    // Any program of the user's can change the settings file that holds the copies. What every user runs is not for it to decide.
    [Fact]
    public void PutBack_WritesForEveryUserOnlyWhatPowerDeskCopied()
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "Directory", "Tool", "Tool", Tool);
        Hives.Command(hives.Machine, "exefile", "runas", "Run as administrator", "\"%1\" %*");
        var before = Hives.Dump(hives.Machine);
        var system = new RegistrySystem(hives);
        var controller = new MenuController(new NullLogger(), system);
        var copy = Assert.Single(Delete(controller, hives.Find("Tool")).Keys);
        var deleted = Hives.Dump(hives.Machine);

        MenuKeyCopy With(Func<MenuValueCopy, MenuValueCopy> change) =>
            copy with { Keys = copy.Keys.Select(k => k with { Values = k.Values.Select(change).ToList() }).ToList() };
        var other = new MenuValueCopy("", 1, Encoding.Unicode.GetBytes("other.exe\0"));
        var runas = hives.Registry.Copy(true, @"exefile\shell\runas")!;
        var forged = new[]
        {
            new MenuKeyCopy(true, @"*\shell\New", [new("", []), new("command", [other])]),
            copy with { Path = @"*\shell\Tool" },
            copy with { Keys = copy.Keys.Select(k => k with { Path = k.Path.Replace("command", "ddeexec") }).ToList() },
            copy with { Keys = [.. copy.Keys, new("command", [other])] },
            With(value => value with { Name = "DelegateExecute" }),
            With(value => value with { Kind = 2 }),
            With(value => value with { Data = other.Data }),
            runas with { Keys = [.. runas.Keys, new("command", [other])] }, // Holds all that is there, then replaces it.
        };
        Assert.All(forged, key =>
        {
            Hives.Set(hives.User, @"Software\PowerDesk\DeletedMenuEntries", MenuRegistry.Checksum(key), key.Path); // Any program can write there.
            var change = controller.PutBack([key], []);
            Assert.Equal((MenuController.Altered, 0), (change.Error, change.Keys.Count));
            Assert.Equal(deleted, Hives.Dump(hives.Machine));
        });

        copy = JsonSerializer.Deserialize<MenuKeyCopy>(JsonSerializer.Serialize(copy))!;
        system.BeforeForget = () => throw new UnauthorizedAccessException();
        var back = controller.PutBack([copy], []);
        Assert.Equal((null, 1), (back.Error, back.Keys.Count)); // The entry is there, even if its checksum still is as well.
        Assert.NotEqual(before, Hives.Dump(hives.Machine));
        system.BeforeForget = null;
        Assert.Null(controller.PutBack([copy], []).Error);
        Assert.Equal(before, Hives.Dump(hives.Machine));
    }

    // If this fails, entries that an earlier version deleted for every user can no longer be put back.
    [Fact]
    public void PutBack_RecognizesCopiesFromEarlierVersions()
    {
        var copy = new MenuKeyCopy(true, @"Directory\shell\Tool", [new("", [new("", 1, [84, 0, 0, 0]), new("Größe", 4, [1, 0, 0, 0])]), new("command", [])]);
        Assert.Equal("8429E1990A78B893115B3EF5217163899F104FF5770EAE72CF637916F179BB17", MenuRegistry.Checksum(copy));
    }

    [Fact]
    public void Delete_LeavesTheMachineAloneWithoutAdministratorAccess()
    {
        using var hives = new Hives(administrator: false);
        Hives.Command(hives.User, "Directory", "Mine", "Mine", Tool);
        Hives.Command(hives.Machine, "Directory", "Everyone's", "Everyone's", Tool);
        var (user, machine) = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));

        var change = Delete(controller, hives.Find("Mine"));
        Assert.Equal((null, 1), (change.Error, change.Keys.Count));
        Assert.Null(PutBack(controller, change).Error);
        Assert.Equal(MenuController.Kept, Delete(controller, hives.Find("Everyone's")).Error);

        Assert.Equal((user, machine), (Hives.Dump(hives.User), Hives.Dump(hives.Machine)));
    }

    // Python registers each version as a key of its own, below an entry that stays the same.
    [Fact]
    public void PutBack_AddsNoOldItemsToANewerSubmenu()
    {
        using var hives = new Hives();
        void Install(string version)
        {
            Hives.Set(hives.Machine, Entry("Python"), "MUIVerb", "Edit with Python");
            Hives.Set(hives.Machine, Entry("Python"), "SubCommands", "");
            Hives.Set(hives.Machine, Entry($@"Python\shell\{version}\command"), "", Tool);
        }
        Install("3.14");
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));
        var deletion = Delete(controller, hives.Find("Edit with Python"));
        Install("3.15");
        var newer = Hives.Dump(hives.Machine);

        var change = PutBack(controller, deletion);

        Assert.Equal((null, true, 0), (change.Error, change.KeptNewer, change.Keys.Count));
        Assert.Equal(newer, Hives.Dump(hives.Machine));
    }

    [Fact]
    public void PutBack_DoesNotCoverAnAppThatIsBackForEveryUser()
    {
        using var hives = new Hives();
        foreach (var name in new[] { "Alone", "Over another" }) Hives.Command(hives.User, "Directory", name, name, Tool);
        Hives.Command(hives.Machine, "Directory", "Over another", "Over another", $"\"{Here}\" \"%1\"");
        var controller = new MenuController(new NullLogger(), new RegistrySystem(hives));
        var deletion = Delete(controller, [.. hives.Scan().Entries]);
        Assert.Equal((null, 2), (deletion.Error, deletion.Keys.Count));
        Hives.Command(hives.Machine, "Directory", "Alone", "Alone", $"\"{Here}\" \"%1\"");

        var change = PutBack(controller, deletion);

        // The user's old command would win over the new one, which works. The other one replaced a command from the start.
        Assert.Equal((null, true, Entry("Over another")), (change.Error, change.KeptNewer, @"Software\Classes\" + change.Keys.Single().Path));
        Assert.Equal((false, true), (hives.Find("Alone").IsMissing, hives.Find("Over another").IsMissing));
        hives.Machine.DeleteSubKeyTree(Entry("Alone"));
        Assert.Equal((false, 2), (PutBack(controller, deletion).KeptNewer, hives.Scan().Entries.Count(e => e.IsMissing)));
    }

    [Theory]
    [InlineData(@"Directory\shell\Tool", true)]
    [InlineData(@"*\SHELL\Tool", true)]
    [InlineData(@"SystemFileAssociations\.png\shell\Tool", true)]
    [InlineData(@"Directory\Background\shellex\ContextMenuHandlers\Tool", true)]
    [InlineData(@"Directory\shell", false)]
    [InlineData(@"Directory\shell\", false)]
    [InlineData(@"Directory\shell\\", false)]
    [InlineData(@"Directory\shell\Tool\command", false)]
    [InlineData(@"\shell\Tool", false)]
    [InlineData(@"shell\Tool", false)]
    [InlineData(@"Directory\shellex\ContextMenuHandlers", false)]
    [InlineData(@"Directory\shellex\PropertySheetHandlers\Tool", false)]
    [InlineData("Directory", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Delete_AcceptsOnlyTheKeyOfOneEntry(string? path, bool valid)
    {
        using var hives = new Hives();
        Hives.Command(hives.Machine, "Directory", "Tool", "Tool");
        Hives.Command(hives.User, "Directory", "Tool", "Tool");
        var before = (Hives.Dump(hives.User), Hives.Dump(hives.Machine));

        Assert.Equal(valid, MenuRegistry.IsEntryPath(path));
        if (valid) return;
        foreach (var forEveryone in new[] { true, false })
        {
            var copy = new MenuKeyCopy(forEveryone, path!, [new("", [])]);
            Assert.Throws<ArgumentException>(() => hives.Registry.Copy(forEveryone, path!));
            Assert.Throws<ArgumentException>(() => hives.Registry.Delete(copy));
            Assert.Throws<ArgumentException>(() => hives.Registry.Restore(copy));
        }
        Assert.Equal(before, (Hives.Dump(hives.User), Hives.Dump(hives.Machine)));
    }
}
