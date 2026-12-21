# PowerDesk

A modular, local-first PC tool hub for Windows - inspired by Microsoft PowerToys, designed to grow one tool at a time.

PowerDesk is in beta. This guide describes the source tree. See the [release notes](https://github.com/Mxlted/PowerDesk/releases) for the features included in each download.

PowerDesk currently includes these built-in tools:

- **[WindowSizer](https://github.com/Mxlted/WindowSizer)** - resize, snap, pin, center, or move windows across monitors. Save sizes and layouts in physical pixels. If several windows belong to the same app, select one before applying its layout. WindowSizer checks the window’s owner before acting and pauses automatic refresh when you leave the page. Global shortcuts still work in the background. Open **Hotkeys** to see which combinations are active and choose **Re-apply** after resolving a conflict.
- **[StartupPilot](https://github.com/Mxlted/StartupPilot)** - review registry entries, Startup folders, scheduled tasks and service startup types. An incomplete scan names the affected sources and keeps the rows it could read. Press `F5` to retry. PowerDesk checks the selected entry before a change or undo and verifies the result before recording it. Use **History** to undo changes one at a time or export a CSV. Drop a program or shortcut onto the page to add it to your Startup folder.
- **MonitorDesk** - inspect display bounds and work areas, edit positions, or compare a saved layout with the current desktop before confirming a change. Layouts keep the current resolutions. Check any match by monitor number carefully. Missing or ambiguous displays block Apply. Use **Restore previous** to return to the layout before your last change in this session. Reconnect the same displays at their original resolutions first. Export layouts as JSON or drop a layout file onto the page to import it.
- **DnsDesk** - compare current and proposed IPv4 and IPv6 servers for the selected adapter before confirming a preset, custom addresses or **Automatic (DHCP)**. PowerDesk checks each change and stops if it cannot verify the result. Earlier changes may still be in effect. Press `F5` to check the adapter again. **Flush DNS** clears the resolver cache separately.
- **HashDesk** - compute SHA256, SHA1 and MD5 locally for files or text. Drop files or folders to hash up to 500 top-level files per folder. Choose **Cancel** while finding or hashing files to keep completed results and start again. Drop a `.sha256`, `.sha1` or `.md5` file to load its first digest and check the file it names in the same folder. HashDesk uses the first checksum file you select, or the first one found in a folder if you select none.
- **HostProfiles** - drop a hosts file to import it, edit profiles and export them as text. Review added and removed lines in **Changes** before applying a profile. If PowerDesk detects an outside edit, it stops the write. Choose **Reload hosts** (`F5`) to update the comparison and keep your draft. **Backups** opens the folder with a separate, byte-for-byte copy of each file PowerDesk replaces.
- **ColorPicker** - use **Pick screen** to sample the spot you click, even if you move the pointer right away. Right-click, press `Esc` or switch windows to cancel. **Sample under cursor** reads the current position immediately. Use **Choose color** to compare the original and new colors. On the color field, the arrow keys adjust saturation and lightness. Hold Shift for larger steps. Use the hue slider or enter a value like `#ff8000`, `rgb(255, 128, 0)` or `hsl(30, 100%, 50%)`. Press `Enter` to add it to recent colors. Copy HEX, RGB or HSL with enough precision to reproduce the exact color.
- **FileLockFinder** - drop a file or folder to find lock owners with Windows Restart Manager. Folder scans check up to 512 files across 4,096 entries. A partial scan tells you when a limit was reached or folders were skipped. Choose **Cancel scan** or change the path to discard a scan. **Stop process** requires a verified process ID and start time. After confirmation, PowerDesk checks that the same process still holds a lock, then refreshes the results.
- **PathEditor** - edit User or Machine PATH entries, check for duplicate or missing folders, and restore backups. Drop folders or programs onto the page to add their folders. Save backs up the original value first. If the backup fails or PowerDesk detects an outside change, it keeps your draft and stops the write. Use **Copy PATH** before reloading to keep your edits.

PowerDesk runs locally without an account or internet connection and collects no telemetry.

---

## Beta warning - read this first

PowerDesk is **in active beta**. Some tools directly edit Windows registry keys, Startup folders, scheduled tasks, service start types, DNS settings, the hosts file, and PATH. Used carelessly, those changes can:

- Stop drivers, vendor utilities, or input devices from loading at boot
- Disable or misconfigure services your apps or games rely on
- Break name resolution by setting bad DNS servers or hosts-file entries
- Break developer tools or app launchers by removing PATH entries
- Stop a process that still has unsaved work
- Move the primary display or leave pending display settings if a layout change and its rollback both fail. Check **Display settings** before restarting.
- Leave your machine in a state that takes Task Manager or `services.msc` to recover from

**Do not change anything if you don't know what it is.** When in doubt, look the item up before toggling, applying, removing, or stopping it. If you're not comfortable with the consequences of changing low-level Windows settings, this tool is not for you yet.

PowerDesk includes guardrails where possible: StartupPilot has change history with undo, HostProfiles and PathEditor keep backups, admin-only actions are gated, and destructive actions ask for confirmation.

---

## Install

1. Go to the [Releases page](https://github.com/Mxlted/PowerDesk/releases).
2. Download `PowerDesk.exe` from the latest release.
3. Double-click to run. No installer, no .NET runtime needed - it's a single self-contained file.

PowerDesk normally starts without administrator rights. For changes that require them, save your work and choose **Settings → Relaunch as administrator**.

When upgrading, exit PowerDesk from the tray before replacing the executable. The new copy reads your existing settings, profiles, layouts and backups. To keep a snapshot, copy `%LocalAppData%\PowerDesk\` to another folder while the app is closed.

### Requirements

- Windows 10 (version 1809, build 17763) or Windows 11
- 64-bit (x64)

---

## What you get

- Choose Dark, Light or OLED Dark in **Settings**. The dashboard shows tools, window and startup counts, and activity from this session. A shield marks tools with actions that need administrator access.
- Dialogs and the tray menu follow the selected theme. Confirmations show the action to be taken. Destructive prompts start with **Cancel** focused. File and folder pickers use Windows controls.
- Dark/OLED-aware native title bar, including elevated windows
- Tray shortcuts open tools, rescan startup items and snap the foreground window. If tray setup fails, PowerDesk stays on the taskbar when minimized and exits when closed.
- The dashboard updates when counts change. A dash means a count is unavailable or the startup scan was incomplete.
- A dot beside a tool in the sidebar and **Needs attention** on the dashboard flag a problem during startup. Hover over the tool for details. If the tool opens, you can still use its available features and retry the failed operation.
- Global hotkeys for window snapping (defaults: `Ctrl+Alt+Arrow`, `Ctrl+Alt+C`, `Ctrl+Alt+M`)
- Press `Ctrl+B` or use the button next to **PowerDesk** to collapse the sidebar for wider tables. PowerDesk remembers the sidebar width. Collapsing clears the search, and starting a search expands the sidebar.
- Press `Ctrl+F` to search by tool name or action, such as “flush DNS”, “locked file” or “screen color”. Use `↑` and `↓` to choose a match, `Enter` to open it and `Esc` to clear the search.
- Press `Ctrl+1` for Dashboard or `Ctrl+,` for Settings. `F5` refreshes WindowSizer, StartupPilot, MonitorDesk, DnsDesk, HostProfiles, FileLockFinder or PathEditor, even with focus in the sidebar. FileLockFinder needs a target. PathEditor asks before discarding edits.
- In WindowSizer’s shortcut recorder, `Esc` clears the combination and `Tab` moves to the action list. In HashDesk’s **Text** tab, `Ctrl+Enter` computes the hashes.
- Drop files from Explorer onto HashDesk, FileLockFinder, PathEditor, HostProfiles, StartupPilot or MonitorDesk. The original files stay in place. If a drag source only allows moving files, use the tool’s picker instead.
- PowerDesk remembers the window size and position and adjusts to each display’s scale. At the minimum window size (1120 × 680 in Windows layout units), scroll across wide tables to see all columns. Hover over a long status message or tab to it to read the full text.
- Launching PowerDesk again brings the existing window forward. Cancelling an administrator prompt leaves that window running.
- Saved monitor layouts and editable display positions
- Admin-aware utilities for startup control, DNS, hosts profiles, file locks, and PATH
- Static DNS profiles skip IPv6 when the adapter has no usable IPv6 route. Automatic DNS can still clear manual IPv6 servers.
- Local data only - settings live in `%LocalAppData%\PowerDesk\`

---

## Build from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows.

```powershell
git clone https://github.com/Mxlted/PowerDesk.git
cd PowerDesk
dotnet run --project .\PowerDesk\PowerDesk.csproj
```

Run the xUnit suite without administrator rights. Tests use disposable files and simulated system changes.

```powershell
dotnet test .\PowerDesk.slnx -c Release
```

Build, test, and publish a single-file self-contained release into `.\build\` in one go:

```powershell
.\build.ps1            # add -SkipTests to publish without running the suite
```

The build folder contains `PowerDesk.exe`, this README, the license and `build-info.txt` with the version and SHA-256. To check the executable, compare the recorded hash with `Get-FileHash .\build\PowerDesk.exe -Algorithm SHA256`.

---

## Data and privacy

Everything PowerDesk stores lives under `%LocalAppData%\PowerDesk\`:

```
settings.json                          shared app preferences
logs\powerdesk.log                     rolling log (2 MB cap)
Modules\WindowSizer\settings.json      size presets, layout presets, hotkeys
Modules\StartupPilot\settings.json     notes, pinned items, history
Modules\MonitorDesk\settings.json      saved monitor layouts
Modules\HostProfiles\settings.json     saved hosts-file profiles
Modules\HostProfiles\hosts-backup-*    hosts-file backups
Modules\PathEditor\settings.json       PATH backup history
```

If a settings file is missing or damaged, PowerDesk looks for a readable `.tmp` or `.bak` copy next to it. When it restores a damaged file, it keeps the original with a `.unreadable-…` suffix. If recovery fails, a warning lists the affected files and PowerDesk pauses saving to them. Use **Settings → Open settings folder**, exit PowerDesk, then repair or move those files before restarting.

**Settings → Reset all data** removes PowerDesk from Windows startup and permanently deletes every file in the data folder, including backups and logs. Move anything you want to keep elsewhere first. Changes you already made to Windows with the tools stay in effect.

PowerDesk checks for locked or read-only files before making changes. If it cannot confirm removal from startup, it keeps your files. If deletion stops partway through, PowerDesk reports how far it got and closes without saving over the reset. Check the folder before trying again. After a successful reset, PowerDesk restarts with defaults. If the restart fails, open it manually.

---

## License

PowerDesk is released under the [MIT License](LICENSE)

---

## Contributing

PowerDesk is built to grow. Each tool is a self-contained module under `PowerDesk/Modules/<Name>/` implementing a single `IPowerDeskModule` interface. New tools can be added without touching the shell.

Pure logic (parsers, validators, layout matching, history bookkeeping) lives in `Modules/<Name>/Services/<Name>Logic.cs`-style helpers so it can be covered by `PowerDesk.Tests/Modules/<Name>Tests.cs` without touching the registry, hosts file, PATH, DNS, or the screen. Please keep the suite green (`dotnet test .\PowerDesk.slnx`) and add tests for any new logic.

Bug reports and ideas: open an issue.
