using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using PowerDesk.Modules.MenuDesk.Models;

namespace PowerDesk.Modules.MenuDesk.Services;

/// <summary>A registry class Explorer reads menu entries from, and what is right-clicked to see them.</summary>
internal sealed record MenuClass(string Name, string Text, MenuPlaces Places, IReadOnlyList<string> FileTypes)
{
    public MenuClass(string name, string text, MenuPlaces places) : this(name, text, places, []) { }
}

/// <summary>Pure rules shared by the scanner, the registry layer and the view model.</summary>
internal static partial class MenuDeskLogic
{
    /// <summary>Written into every value PowerDesk adds, so its changes can be found and undone without other records.</summary>
    public const string Marker = "Hidden by PowerDesk";
    public const string FileTypesKey = "SystemFileAssociations";

    public static readonly IReadOnlyList<MenuClass> CommonClasses =
    [
        new("*",                         "Files",              MenuPlaces.Files),
        new("AllFilesystemObjects",      "Files and folders",  MenuPlaces.Files | MenuPlaces.Folders),
        new("Directory",                 "Folders",            MenuPlaces.Folders),
        new("Folder",                    "Folders and drives", MenuPlaces.Folders | MenuPlaces.Drives),
        // The desktop is a folder window too, so it also shows the entries of a folder's background.
        new(@"Directory\Background",     "Folder background",  MenuPlaces.Background | MenuPlaces.Desktop),
        new("DesktopBackground",         "Desktop",            MenuPlaces.Desktop),
        new("Drive",                     "Drives",             MenuPlaces.Drives),
        new("LibraryFolder",             "Libraries",          MenuPlaces.Folders),
        new(@"LibraryFolder\Background", "Library background", MenuPlaces.Background),
    ];

    private static readonly Dictionary<string, string> TypeGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio"] = "Audio", ["image"] = "Images", ["video"] = "Videos", ["text"] = "Text files",
        ["document"] = "Documents", ["compressed"] = "Archives", ["system"] = "System files", ["application"] = "Programs",
        ["Directory.Audio"] = "Music folders", ["Directory.Image"] = "Picture folders", ["Directory.Video"] = "Video folders",
    };

    /// <summary>
    /// The words Explorer shows for components that do not name themselves clearly.
    /// Each was read from a menu that the shell built or from the component's own text resources.
    /// </summary>
    private static readonly Dictionary<string, string> MenuText = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{7BA4C740-9E81-11CF-99D3-00AA004AE837}"] = "Send to",
        ["{F3D06E7C-1E45-4A26-847E-F9FCDEE59BE0}"] = "Copy as path",
        ["{E2BF9676-5F8F-435C-97EB-11607A5BEDF7}"] = "Share",
        ["{F81E9010-6EA4-11CE-A7FF-00AA003CA9F6}"] = "Give access to",
        ["{596AB062-B4D2-4215-9F74-E9109B0A8153}"] = "Restore previous versions",
        ["{09799AFB-AD67-11D1-ABCD-00C04FC30936}"] = "Open with",
        ["{3DAD6C5D-2167-4CAE-9914-F99E41C12CFA}"] = "Include in library",
        ["{470C0EBD-5D73-4D58-9CED-E91E22E23282}"] = "Pin to Start",
        ["{D969A300-E7FF-11D0-A93B-00A0C90F2719}"] = "New",
        ["{37EA3A21-7493-4208-A011-7F9EA79CE9F5}"] = "Open file location",
        ["{1D27F844-3A1F-4410-85AC-14651078412D}"] = "Troubleshoot compatibility",
        ["{7AD84985-87B4-4A16-BE58-8B72A5B390F7}"] = "Cast to Device",
        ["{FFE2A43C-56B9-4BF5-9A79-CC6D4285608A}"] = "Rotate right, Rotate left",
        ["{09A47860-11B0-4DA5-AFA5-26D86198A780}"] = "Scan with Microsoft Defender",
        ["{474C98EE-CF3D-41F5-80E3-4AAB0AB04301}"] = "Always available offline",
        ["{0BF754AA-C967-445C-AB3D-D8FDA9BAE7EF}"] = "Next desktop background",
        ["{CA6CC9F1-867A-481E-951E-A28C5E4F01EA}"] = "Edit in Notepad",
        ["{9F156763-7844-4DC4-B2B1-901F640F5155}"] = "Open in Terminal",
        // PowerToys registers these twice: for the short Windows 11 menu and for the full one.
        ["{1861E28B-A1F0-4EF4-A1FE-4C8CA88E2174}"] = "Rename with PowerRename",
        ["{0440049F-D1DC-4E46-B27B-98393D79486B}"] = "Rename with PowerRename",
        ["{AAF1E27D-4976-49C2-8895-AAFA743C0A7E}"] = "Unlock with File Locksmith",
        ["{84D68575-E186-46AD-B0CB-BAEB45EE29C0}"] = "Unlock with File Locksmith",
        ["{51B4D7E5-7568-4234-B4BB-47FB3C016A69}"] = "Resize with Image Resizer",
    };

    // Windows supplies the text for these commands when they do not carry their own.
    private static readonly Dictionary<string, string> StandardCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["open"] = "Open", ["openas"] = "Open with", ["opennew"] = "Open in new window", ["edit"] = "Edit",
        ["print"] = "Print", ["preview"] = "Preview", ["play"] = "Play", ["explore"] = "Explore", ["find"] = "Search",
        ["runas"] = "Run as administrator", ["runasuser"] = "Run as different user", ["properties"] = "Properties",
    };

    private static readonly string[] NameSuffixes =
        [" Class", " Handler", " Context Menu", " Extension", " Extensions", " Ext", " Shell"];

    // ---------------------------------------------------------------- Classes

    public static MenuClass ClassFor(string name) =>
        CommonClasses.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ??
        TypeClass(name, [TypeName(name)]);

    public static MenuClass TypeClass(string name, IReadOnlyList<string> types) =>
        new(name, string.Join(", ", types), MenuPlaces.FileTypes, types);

    /// <summary>"SystemFileAssociations\image" is "Images"; anything unknown keeps its registry name.</summary>
    public static string TypeName(string name)
    {
        var type = name[(name.LastIndexOf('\\') + 1)..];
        return type.StartsWith('.') ? type.ToLowerInvariant() : TypeGroups.GetValueOrDefault(type, type);
    }

    /// <summary>True for the class of the app that opens a file type, as opposed to a class that adds entries to many types.</summary>
    public static bool OwnsFileType(string cls) =>
        !cls.StartsWith(FileTypesKey + @"\", StringComparison.OrdinalIgnoreCase) &&
        !CommonClasses.Any(c => c.Name.Equals(cls, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The command that double-click runs, or null when another class decides. Hiding it would change what double-click does.
    /// Windows tries the names in the shell key's default value, or "open" when that is empty, then takes the first command by name.
    /// Folders and drives name one that does not exist, which leaves the choice to the Folder class.
    /// </summary>
    /// <param name="shown">The commands that a plain right-click shows. Windows skips the rest.</param>
    public static string? DoubleClickCommand(string cls, string? listed, IReadOnlyCollection<string> shown)
    {
        string[] names = string.IsNullOrEmpty(listed) ? ["open"] : listed.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        var named = names.FirstOrDefault(n => shown.Contains(n, StringComparer.OrdinalIgnoreCase));
        if (named is not null) return named;
        var decides = OwnsFileType(cls) || string.IsNullOrEmpty(listed) && cls.ToUpperInvariant() is "DIRECTORY" or "DRIVE";
        return decides ? shown.Min(StringComparer.OrdinalIgnoreCase) : null;
    }

    // ---------------------------------------------------------------- Component IDs

    /// <summary>Explorer accepts a handler ID only as "{8-4-4-4-12}" with nothing around it. Returns the upper-case form.</summary>
    public static string? HandlerId(string? text) =>
        text is { Length: 38 } && Guid.TryParseExact(text, "B", out var id) ? Format(id) : null;

    /// <summary>App manifests leave the braces out.</summary>
    public static string? ManifestId(string? text) => Guid.TryParse(text, out var id) ? Format(id) : null;

    private static string Format(Guid id) => id.ToString("B").ToUpperInvariant();

    // ---------------------------------------------------------------- Names

    [GeneratedRegex(@"\s*\(&[^&)]\)")]
    private static partial Regex BracketedAccelerator();

    [GeneratedRegex("(?<=[a-z0-9]|[A-Z]{2})(?=[A-Z][a-z])")]
    private static partial Regex WordBoundary();

    [GeneratedRegex(@"^\w+(\.\w+)+$")]
    private static partial Regex TypeNamePattern();

    /// <summary>Removes the access-key marks and shortcut hint that Explorer turns into underlines and right-aligned text.</summary>
    public static string CleanLabel(string? text) =>
        BracketedAccelerator().Replace((text ?? string.Empty).Split('\t')[0], string.Empty)
            .Replace("&&", "\0").Replace("&", string.Empty).Replace('\0', '&').Trim();

    /// <summary>
    /// Explorer uses the command's text, then the words Windows has for standard commands, then the key name.
    /// A command run by a component supplies its own words, so the registry only hints at them.
    /// </summary>
    public static string CommandName(string? text, string verb, bool runByComponent)
    {
        var label = CleanLabel(text);
        if (label.Length > 0) return runByComponent ? Trimmed(label) : label;
        return StandardCommands.TryGetValue(verb, out var standard) ? standard : runByComponent ? Words(verb) : verb.Trim();
    }

    /// <summary>
    /// An extension writes its menu text only when Explorer runs it, so the name comes from what it says about itself:
    /// its registered name, a registry key written for people, its file description, its product, then any other key.
    /// </summary>
    public static string ComponentName(string? clsid, string? registered, string? description, string? product, string key)
    {
        if (clsid is not null && MenuText.TryGetValue(clsid, out var known)) return known;
        foreach (var candidate in new[] { Meaningful(registered), key.Contains(' ') ? key : null, description, product, Words(key) })
            if (Trimmed(candidate) is { Length: > 0 } name) return name;
        return clsid ?? key;
    }

    /// <summary>An app's display name, with the command added when one app has several.</summary>
    public static string AppName(string clsid, string app, string command, bool several)
    {
        if (MenuText.TryGetValue(clsid, out var known)) return known;
        var name = Trimmed(app) is { Length: > 0 } trimmed ? trimmed : app;
        return several && Words(command) is { Length: > 0 } words ? $"{name}: {words}" : name;
    }

    // Development tools fill in names such as "RUShellExt Class" and "Namespace.TypeName", which say nothing.
    private static string? Meaningful(string? registered)
    {
        var name = registered?.Trim() ?? string.Empty;
        if (name.EndsWith(" Class", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^" Class".Length].Trim();
            if (!name.Contains(' ')) return null;
        }
        return name.Length == 0 || TypeNamePattern().IsMatch(name) || HandlerId(name) is not null ? null : name;
    }

    /// <summary>Drops endings such as "Shell Extension", also when the words run together as in "FileConverterExtension".</summary>
    private static string Trimmed(string? text)
    {
        var name = text?.Trim() ?? string.Empty;
        if (!name.Contains(' ') && Words(name) is var words && Ending(words) is not null) name = words;
        while (Ending(name) is { } ending) name = name[..^ending.Length].TrimEnd(' ', '-');
        return name;

        static string? Ending(string name) => NameSuffixes.FirstOrDefault(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"OpenTerminalHere" becomes "Open Terminal Here". Names such as "WinRAR" stay whole.</summary>
    internal static string Words(string? name) =>
        HandlerId(name?.Trim()) is not null ? string.Empty
        : string.Join(' ', WordBoundary().Replace(name ?? string.Empty, " ").Split([' ', '.', '_'], StringSplitOptions.RemoveEmptyEntries));

    // ---------------------------------------------------------------- Files

    /// <summary>The file in an icon value such as "C:\app.exe,-101", when that file carries its own icon.</summary>
    public static string IconFile(string? icon)
    {
        var text = Environment.ExpandEnvironmentVariables(icon ?? string.Empty).Trim();
        var comma = text.LastIndexOf(',');
        if (comma > 0 && int.TryParse(text.AsSpan(comma + 1).Trim(), out _)) text = text[..comma];
        text = text.Trim().Trim('"');
        return text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || text.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)
            ? text : string.Empty;
    }

    /// <summary>
    /// The file behind a component, as registered. .NET Framework extensions register the runtime and name their own file in CodeBase.
    /// </summary>
    public static string ComponentFile(string? library, string? codeBase)
    {
        var path = (library ?? string.Empty).Trim().Trim('"');
        return FileName(path).Equals("mscoree.dll", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(codeBase, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : path;
    }

    /// <summary>
    /// What else a command line can mean when the file it seems to name is not there. Without quotes, any space can end the path
    /// or be part of it, and ".exe" can be left out. Windows tries these too.
    /// </summary>
    public static IEnumerable<string> OtherPaths(string line, string path)
    {
        line = Environment.ExpandEnvironmentVariables(line);
        var start = line.IndexOf(path, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return [];
        var text = line[start..].Split('"')[0];
        var quoted = start > 0 && line[start - 1] == '"';
        return Enumerable.Range(1, text.Length).Where(end => end == text.Length || !quoted && text[end] is ' ' or '\t' or ',')
            .SelectMany(end => new[] { text[..end], text[..end] + ".exe" });
    }

    /// <summary>
    /// Whether a path is complete enough to look for its file. Windows finds a name without a folder in more places than
    /// PowerDesk looks in, and a path without an extension can be one that was cut off at a space.
    /// </summary>
    public static bool NamesOneFile(string path) =>
        Path.IsPathFullyQualified(path) && path[1] == ':' && Path.HasExtension(path) && !path.Contains('%');

    /// <summary>Explorer loads the extensions in its own libraries without checking the block list.</summary>
    public static bool IsBuiltIntoExplorer(string file) => FileName(file).ToLowerInvariant() is "shell32.dll" or "windows.storage.dll";

    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    // ---------------------------------------------------------------- App manifests

    /// <summary>Finds the right-click commands an app package declares for Explorer.</summary>
    public static IReadOnlyList<(string Clsid, string Type, string Command)> ParseManifest(string manifest)
    {
        // Few packages declare one, so skip the rest before parsing.
        if (!manifest.Contains("windows.fileExplorerC", StringComparison.Ordinal)) return [];

        using var reader = XmlReader.Create(new StringReader(manifest),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var found = new List<(string, string, string)>();
        foreach (var extension in XDocument.Load(reader).Descendants().Where(e => e.Name.LocalName == "Extension"))
        {
            var category = extension.Attribute("Category")?.Value;
            var commands = category switch
            {
                "windows.fileExplorerContextMenus" => extension.Descendants()
                    .Where(e => e.Name.LocalName == "ItemType")
                    .SelectMany(type => type.Elements().Where(e => e.Name.LocalName == "Verb"), (type, verb) =>
                        (Id: verb.Attribute("Clsid")?.Value, Type: type.Attribute("Type")?.Value, Command: verb.Attribute("Id")?.Value)),
                "windows.fileExplorerClassicContextMenuHandler" => extension.Descendants()
                    .Where(e => e.Name.LocalName == "ExtensionHandler")
                    .Select(e => (Id: e.Attribute("Clsid")?.Value, Type: e.Attribute("Type")?.Value, Command: (string?)null)),
                _ => [],
            };
            foreach (var (id, type, command) in commands)
                if (ManifestId(id) is { } clsid && !string.IsNullOrWhiteSpace(type))
                    found.Add((clsid, type, command ?? string.Empty));
        }
        return found;
    }

    // ---------------------------------------------------------------- Places

    /// <summary>Lists places in a fixed order and puts every file type on one line.</summary>
    public static IReadOnlyList<MenuPlacement> Placements(IEnumerable<(MenuClass Class, MenuLocation Location)> registrations)
    {
        var all = registrations.ToList();
        var lines = new List<MenuPlacement>();
        foreach (var cls in CommonClasses)
        {
            var here = all.Where(r => r.Class.Name.Equals(cls.Name, StringComparison.OrdinalIgnoreCase)).Select(r => r.Location).ToList();
            if (here.Count > 0) lines.Add(new() { Places = cls.Places, Text = cls.Text, Detail = cls.Text, Locations = here });
        }
        var types = all.Where(r => r.Class.Places == MenuPlaces.FileTypes).ToList();
        if (types.Count > 0)
        {
            var names = types.SelectMany(r => r.Class.FileTypes).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n.StartsWith('.')).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            lines.Add(new()
            {
                Places = MenuPlaces.FileTypes, Text = Shorten(names, 3), Detail = Shorten(names, 60),
                Locations = types.Select(r => r.Location).ToList(),
            });
        }
        return lines;
    }

    internal static string Shorten(IReadOnlyList<string> names, int shown) =>
        names.Count <= shown + 1 ? string.Join(", ", names)
        : $"{string.Join(", ", names.Take(shown))} and {names.Count - shown} more";

    /// <summary>Plain text for a bug report or a search.</summary>
    public static string Details(MenuEntry entry)
    {
        var lines = new List<string> { entry.Name, $"Status: {entry.StatusLabel}", $"Type: {entry.KindLabel}" };
        if (entry.Publisher.Length > 0) lines.Add($"Publisher: {entry.Publisher}");
        lines.AddRange(new[] { entry.LockReason, entry.MissingNote, entry.ShiftNote }.OfType<string>());
        lines.Add($"Shows on: {string.Join("; ", entry.Placements.Select(p => p.Detail))}");
        if (entry.Condition.Length > 0) lines.Add($"Only when: {entry.Condition}");
        if (entry.Program.Length > 0) lines.Add($"{(entry.Kind == MenuEntryKind.App ? "Package" : "Program")}: {entry.Program}");
        if (entry.Command.Length > 0) lines.Add($"{(entry.Kind == MenuEntryKind.Command ? "Command" : "Component ID")}: {entry.Command}");
        if (entry.RegistryPaths.Length > 0) lines.Add($"Registry:{Environment.NewLine}{entry.RegistryPaths}");
        return string.Join(Environment.NewLine, lines);
    }

    // ---------------------------------------------------------------- History

    public const int HistoryLimit = 200;

    /// <summary>Drops the oldest changes. History is kept newest first.</summary>
    public static void TrimHistory(IList<MenuHistoryEntry> history)
    {
        while (history.Count > HistoryLimit) history.RemoveAt(history.Count - 1);
    }
}
