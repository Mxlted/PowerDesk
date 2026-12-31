using System;
using System.Collections.Generic;
using System.IO;
using PowerDesk.Core.Logging;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace PowerDesk.Modules.MenuDesk.Services;

/// <summary>A right-click command declared in an app package's manifest.</summary>
internal sealed record PackagedCommand(string Clsid, string Type, string Command)
{
    public string App { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public string PackageName { get; init; } = string.Empty;
    public string Logo { get; init; } = string.Empty;
    public bool IsWindows { get; init; }
}

/// <summary>
/// Reads the entries that app packages add. These fill the short Windows 11 menu and also appear under Show more options.
/// Windows keeps them in each package's manifest, not in the registry keys used by other entries.
/// </summary>
internal static class PackagedMenus
{
    public static (IReadOnlyList<PackagedCommand> Commands, bool Complete) Read(ILogger log)
    {
        var commands = new List<PackagedCommand>();
        var complete = true;
        foreach (var package in new PackageManager().FindPackagesForUser(string.Empty))
        {
            try
            {
                if (package.IsFramework || package.IsResourcePackage) continue;
                var found = MenuDeskLogic.ParseManifest(File.ReadAllText(Path.Combine(package.InstalledLocation.Path, "AppxManifest.xml")));
                if (found.Count == 0) continue;

                var (app, publisher, logo) = (Text(() => package.DisplayName), Text(() => package.PublisherDisplayName),
                    Text(() => package.Logo?.LocalPath));
                foreach (var (clsid, type, command) in found)
                    commands.Add(new(clsid, type, command)
                    {
                        App = app.Length > 0 ? app : package.Id.Name, Publisher = publisher, PackageName = package.Id.FullName,
                        Logo = logo, IsWindows = package.SignatureKind == PackageSignatureKind.System,
                    });
            }
            // A package can stay registered after its files are removed. It adds nothing to the menu.
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex)
            {
                complete = false;
                log.Warn($"Menu scan (app package): {ex.Message}");
            }
        }
        return (commands, complete);
    }

    // Windows throws for a name or logo that a damaged package cannot supply.
    private static string Text(Func<string?> read)
    {
        try { return read()?.Trim() ?? string.Empty; }
        catch (Exception) { return string.Empty; }
    }
}
