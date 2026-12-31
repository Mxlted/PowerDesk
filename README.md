# PowerDesk

PowerDesk is a set of ten Windows utilities inspired by Microsoft PowerToys. They run from one `.exe` and work offline. PowerDesk doesn't need an account or collect telemetry.

**[Download PowerDesk.exe](https://github.com/Mxlted/PowerDesk/releases/latest/download/PowerDesk.exe)** · [Release notes and checksums](https://github.com/Mxlted/PowerDesk/releases/latest)

## Install

Double-click `PowerDesk.exe` to run it on Windows 10 (version 1809 or later) or Windows 11. The x64 download includes .NET, so there's nothing else to install.

By default, closing the window sends PowerDesk to the system tray. To quit, right-click the tray icon and choose **Exit**. You can change this under **Settings → Minimize to tray on close**.

To upgrade, exit PowerDesk and replace the exe. Your settings, profiles, layouts and backups stay in `%LocalAppData%\PowerDesk\`. If you'd like a copy, back up that folder while the app is closed.

> [!WARNING]
> PowerDesk is still in beta. Several tools change Windows settings directly. Disabling the wrong service can keep an app from starting, and a bad DNS or hosts entry can make sites unreachable. Resetting PowerDesk won't undo those changes.

You can run PowerDesk without admin rights. A shield marks tools with actions that need them. Save your edits before choosing **Settings → Relaunch as administrator**.

## Getting around

If Windows won't let you rename a file because it's in use, press `Ctrl+F` in PowerDesk, type `locked file` and hit `Enter`. Drop the file from Explorer onto FileLockFinder to see what's holding it open.

You can also search for `flush DNS` or `screen color`. Use `↑` and `↓` to pick a match and `Esc` to clear the search.

| Default shortcut | Action |
| --- | --- |
| `Ctrl+F` | Search by tool name or task |
| `Ctrl+B` | Collapse or expand the sidebar |
| `Ctrl+1` | Open the dashboard |
| `Ctrl+,` | Open Settings |
| `F5` | Refresh the current tool, except HashDesk and ColorPicker |
| `Ctrl+Alt+Arrow` | Snap the active window to that side of the screen |
| `Ctrl+Alt+C` | Center the active window |
| `Ctrl+Alt+M` | Maximize the active window |

The `Ctrl+Alt` shortcuts work even when PowerDesk is in the tray. Edit them in **WindowSizer → Hotkeys** or disable global hotkeys in **Settings**.

The dashboard shows window and startup counts alongside recent activity. A dash means a count is unavailable or the scan was incomplete. If you see **Needs attention**, hover over the dot beside the tool in the sidebar.

Right-click the tray icon to open a tool, rescan startup items or snap the active window. The tray menu and dialogs use the theme you choose in **Settings** (Light, Dark or OLED Dark).

## Tools

### [WindowSizer](https://github.com/Mxlted/WindowSizer)

Under **Sizes**, pick a preset like 1280 × 720 or save your own dimensions in pixels. A layout saves the position too. If you have several windows open from the same app, select one before applying its layout.

Pin a window on top, snap it to an edge or move it to another monitor from **Actions**. If a shortcut isn't working, check **Hotkeys** for conflicts and click **Re-apply** once the combination is free.

### MonitorDesk

Arrange your displays and save the layout. You can export it as JSON and drop that file onto MonitorDesk to import it later.

The preview shows which screens will move. Resolutions stay the same. Double-check displays matched by number. PowerDesk blocks **Apply layout** if a display is missing or the match is ambiguous.

To undo the last change, use **Restore previous** before you quit PowerDesk. You'll need the same monitors at the same resolutions. If both the change and the rollback fail, check Windows **Display settings** before restarting.

### [StartupPilot](https://github.com/Mxlted/StartupPilot)

Check registry entries, Startup folders and scheduled tasks to see what runs at sign-in. Use the **Services** tab to change how Windows starts a service. Drop a program or shortcut onto StartupPilot to add it to your Startup folder.

If part of a scan fails, you'll still see the entries PowerDesk could read. Press `F5` to try again. Open **History** to undo changes one at a time or export them as CSV.

### PathEditor

Edit your **User** PATH or the **Machine** PATH for everyone on the PC. Drop a folder or program onto the list to add its directory, then check for duplicates and missing folders.

Press `Ctrl+S` to save. PowerDesk backs up the old PATH first. If the backup fails or another app has changed PATH, it stops and keeps your edits. Use **Copy PATH** before reloading.

Restoring a backup loads it into the editor. Review the entries and click **Save** to apply them.

### DnsDesk

DnsDesk lists connected adapters, including VPNs. Use **Show all adapters** to include disconnected ones. Select an adapter to see its current DNS servers.

To change DNS, run PowerDesk as administrator. Choose a provider, **Custom** or **Automatic (DHCP)**, then select **Apply DNS** to review and confirm. Presets and custom servers leave IPv6 alone when the adapter has no usable IPv6 route. Automatic can still clear manual IPv6 settings.

PowerDesk checks each change separately. If one fails, earlier changes may still be active. Press `F5` to see what took effect before trying again. **Flush DNS** clears the resolver cache.

### HostProfiles

Drop a hosts file to import it as a profile. You can edit profiles and export them as text. Before applying one, open **Changes** to review the lines it would add or remove.

If PowerDesk detects an outside edit, it stops the write. Press `F5` to reload the file without losing your draft. **Backups** opens the folder with a copy of each hosts file PowerDesk replaced.

### FileLockFinder

Drop a file or folder to see which processes Windows Restart Manager reports. Folder scans stop at 512 files or 4,096 entries. **Partial scan** means PowerDesk hit a limit or skipped folders.

Close the app normally if you can. **Stop process** rechecks the process ID, start time and lock after you confirm, but you can still lose unsaved work.

### HashDesk

Drop files or folders to calculate SHA-256, SHA-1 and MD5 hashes. HashDesk checks up to 500 files per folder and skips subfolders. Cancelling keeps completed results. For text, paste it into the **Text** tab and press `Ctrl+Enter`.

If a download comes with a `.sha256`, `.sha1` or `.md5` file, save both files in the same folder. Drop the checksum file onto HashDesk to check the file it names. HashDesk uses the first hash in the first checksum file you select.

### ColorPicker

Click **Pick screen**, then click the pixel you want. Right-click, press `Esc` or switch windows to cancel. **Sample under cursor** reads the current position immediately.

On the main page, enter a HEX, RGB or HSL value and press `Enter` to add it to recent colors. **Choose color** shows the old and new colors side by side. Use the arrow keys in the color field to adjust saturation and lightness. Hold `Shift` for larger steps.

### MenuDesk

See what Windows and your apps add to Explorer's right-click menu, then turn off what you don't use. A switch covers every place an entry appears. To hide something on folders but keep it on files, select it and use the switches under **Details**. Check **Windows entries** to include the ones that come with Windows.

Turning an entry off uninstalls nothing, and other accounts on the PC keep their menus. MenuDesk leaves out the command that double-click runs, so files still open the same way. Most changes show the next time you right-click. App packages and some extensions can only be switched for all places at once, and need **Restart File Explorer**, which closes open folder windows.

You can delete entries marked **Missing**, whose program is gone. To delete one that still works, first select **Bulk → Allow deleting entries that still work**. Turning it off hides it just as well and is easier to reverse. **No drive** means the program is on a drive that isn't available right now, so the entry counts as working. Some entries are registered for every user, so deleting them needs administrator access and affects everyone. The ones that come with Windows or belong to an app package can only be turned off.

Use **History → Undo last** to revert a change or **Restore all** to turn everything back on. MenuDesk copies an entry before deleting it, so you can also select a deletion under **History** and click **Put back**. The history holds the last 200 changes.

Entries stay off or deleted without PowerDesk, so restore them before you remove it. If you've already removed it, search for `Hidden by PowerDesk` under `HKEY_CURRENT_USER\Software` in Registry Editor. Delete each value it finds, then the key it was in if nothing else is left there. If `HKEY_LOCAL_MACHINE\Software\PowerDesk` is there, you can delete that too. It holds checksums of the entries that MenuDesk deleted for every user. Without them, MenuDesk can't put those entries back, even if you download PowerDesk again.

## Settings and backups

Go to **Settings → Open settings folder** to browse `%LocalAppData%\PowerDesk\`.

```text
settings.json                         App preferences and window position
logs\powerdesk.log                    Rolling log (2 MB)
Modules\WindowSizer\settings.json      Sizes, layouts and hotkeys
Modules\StartupPilot\settings.json     Notes, pins and history
Modules\MonitorDesk\settings.json      Monitor layouts
Modules\HostProfiles\settings.json     Hosts profiles
Modules\HostProfiles\hosts-backup-*    Original hosts files
Modules\PathEditor\settings.json       PATH backups
Modules\MenuDesk\settings.json         Menu change history and deleted entries
```

If a settings file is missing or damaged, PowerDesk looks for a readable `.tmp` or `.bak` copy. When it recovers a damaged file, it keeps the original with a `.unreadable-…` suffix. If recovery fails, PowerDesk lists the affected files and stops saving to them. Exit the app before repairing or moving those files.

**Settings → Reset all data** removes PowerDesk from Windows startup, permanently deletes this folder's contents (including backups and logs) and restarts the app with defaults. Copy anything you want to keep elsewhere first.

PowerDesk checks for locked or read-only files before resetting. If it can't confirm removal from startup, it keeps your files. If deletion stops partway through, check the folder before trying again.

## Build from source

You'll need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows.

```powershell
git clone https://github.com/Mxlted/PowerDesk.git
Set-Location PowerDesk
dotnet run --project .\PowerDesk\PowerDesk.csproj
```

Run the full test suite from PowerShell. It runs in the background at reduced priority, builds into a separate folder and saves logs in `TestResults`. Tests use temporary files and simulate Windows changes.

```powershell
.\test.ps1
```

Use `.\test.ps1 -Wait` to see results in the terminal and fail the command if a test fails. `.\build.ps1` waits for tests to pass before packaging the x64 executable. Add `-SkipTests` if you've already run the tests.

The `build` folder contains `PowerDesk.exe`, this README, the license and `build-info.txt`. Compare the SHA-256 in `build-info.txt` with `Get-FileHash .\build\PowerDesk.exe -Algorithm SHA256`.

## Contributing

[Open an issue](https://github.com/Mxlted/PowerDesk/issues) with the steps to reproduce a bug. **About → Copy diagnostics** includes your Windows version and local data path. Review it before posting.

To add a tool, implement [`IPowerDeskModule`](PowerDesk/Core/Navigation/IPowerDeskModule.cs) under [PowerDesk/Modules](PowerDesk/Modules) and register it in [App.xaml.cs](PowerDesk/App.xaml.cs). Keep parsing and validation separate from Windows calls and add tests in [PowerDesk.Tests/Modules](PowerDesk.Tests/Modules).

## License

[MIT](LICENSE)
