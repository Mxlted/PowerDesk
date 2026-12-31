using System.Runtime.InteropServices;
using System.Text;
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

        private const int AllAccess = 0xF003F, CreateLink = 2, LinkValue = 6;
        private readonly string _dir = Directory.CreateTempSubdirectory("PowerDeskTests-").FullName;
        public readonly RegistryKey User, Machine;
        public readonly MenuRegistry Registry;
        public MenuScanSources Sources = new();

        public Hives()
        {
            (User, Machine) = (Load("user"), Load("machine"));
            User.CreateSubKey(@"Software\Classes").Dispose();
            // Windows ships with these, so that Explorer opens folders and drives whatever else is registered.
            foreach (var cls in new[] { "Directory", "Drive" }) Set(Machine, $@"Software\Classes\{cls}\shell", "", "none");
            Registry = new(User, Machine);
        }

        private RegistryKey Load(string name)
        {
            Assert.Equal(0, RegLoadAppKeyW(Path.Combine(_dir, name + ".dat"), out var handle, AllAccess, 0, 0));
            return RegistryKey.FromHandle(handle);
        }

        public void Dispose()
        {
            Registry.Dispose();
            Directory.Delete(_dir, recursive: true);
        }

        public static void Set(RegistryKey hive, string path, string name, object value)
        {
            using var key = hive.CreateSubKey(path);
            key.SetValue(name, value);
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
            var lines = key.GetValueNames().Order().Select(n => $"{path}|{n}={key.GetValue(n, null, RegistryValueOptions.DoNotExpandEnvironmentNames)}").ToList();
            foreach (var name in key.GetSubKeyNames())
            {
                using var child = key.OpenSubKey(name)!;
                var content = Dump(child, $@"{path}\{name}");
                if (content.Length > 0 || name != "Microsoft") lines.Add($@"{path}\{name}");
                lines.Add(content);
            }
            return string.Join("\n", lines.Where(l => l.Length > 0));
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
        Assert.Equal(@"C:\App\menu.dll", MenuDeskLogic.ComponentFile(@"""C:\App\menu.dll""", null, @"C:\Sys"));
        Assert.Equal(@"C:\Sys\ntshrui.dll", MenuDeskLogic.ComponentFile("ntshrui.dll", null, @"C:\Sys"));
        Assert.Equal(@"C:\App\My Menu.dll", MenuDeskLogic.ComponentFile("mscoree.dll", "file:///C:/App/My%20Menu.dll", @"C:\Sys"));
        Assert.Equal("", MenuDeskLogic.ComponentFile(null, null, @"C:\Sys"));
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
    [InlineData(false, false, "", null)]
    [InlineData(false, true, "Shift", "Appears only when you hold Shift as you right-click.")]
    [InlineData(true, false, "Missing", "The file behind this entry could not be found.")]
    [InlineData(true, true, "Missing", "The file behind this entry could not be found.")]
    public void Details_ExplainEveryLabelThatApplies(bool missing, bool shift, string flag, string? note)
    {
        var place = (MenuDeskLogic.ClassFor("Directory"), new MenuLocation { ShiftOnly = shift, IsOn = true });
        var entry = new MenuEntry { Name = "Tool", Publisher = "Contoso", IsMissing = missing, Placements = MenuDeskLogic.Placements([place]) };

        Assert.Equal((flag, note, "Command from Contoso"), (entry.Flag, entry.FlagNote, entry.Origin));
        var details = MenuDeskLogic.Details(entry);
        Assert.Equal((missing, shift), (details.Contains("could not be found"), details.Contains("hold Shift")));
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
        public MenuScan Scan() => hives.Scan();
        public MenuSwitchState? Read(MenuSwitch target) => hives.Registry.Read(target);
        public void Write(MenuSwitch target, bool on, string name) => hives.Registry.Write(target, on, name);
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
}
