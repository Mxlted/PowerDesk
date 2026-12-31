using System;
using System.Collections.Generic;
using System.Security;
using PowerDesk.Core.Logging;
using PowerDesk.Modules.MenuDesk.Models;

namespace PowerDesk.Modules.MenuDesk.Services;

/// <summary>
/// What Windows holds for one switch. A locked switch must be left alone, such as when a setting for all users overrules it
/// or double-click runs the command. Original is the value to keep for undo in <see cref="MenuSwitch.Original"/>.
/// </summary>
internal sealed record MenuSwitchState(bool IsOn, bool IsOurs, bool IsLocked, string Target, string? Original = null);

/// <summary>Everything MenuDesk asks of Windows.</summary>
internal interface IMenuSystem
{
    MenuScan Scan();

    /// <summary>Null when nothing is registered behind the switch.</summary>
    MenuSwitchState? Read(MenuSwitch target);
    void Write(MenuSwitch target, bool on, string name);

    /// <summary>Tells Explorer that its menus changed.</summary>
    void NotifyChanged();
    DateTime? ExplorerStarted { get; }
    void RestartExplorer();
}

/// <summary>
/// A switch to set, with the state the list shows. Undo and restore leave the state out: they only need the
/// switch to end up right, so one that already is, is gone or is now locked counts as done.
/// </summary>
internal sealed record MenuRequest(MenuSwitch Switch, string Name, bool? IsOn = null, string? Target = null);

internal sealed class MenuChange
{
    /// <summary>The latest state of each switch that was read. Null means nothing is registered there any more.</summary>
    public Dictionary<MenuSwitch, MenuSwitchState?> States { get; } = [];
    /// <summary>The switches that were written and then read back in the requested state.</summary>
    public List<MenuSwitch> Changed { get; } = [];
    public string? Error { get; set; }
    public bool RequiresRescan { get; set; }
}

/// <summary>Every change, including bulk changes, undo and restore, is checked before the write and read back after it.</summary>
internal sealed class MenuController(ILogger log, IMenuSystem system)
{
    // The list is read again after any of these.
    internal const string Stale = "This entry changed outside PowerDesk. Check the updated list and try again.";
    internal const string Unverified = "Could not verify the change. The list now shows the current state.";
    internal const string Overruled = "A setting for every user of this PC hides this entry too, so it stays off.";

    public MenuChange Set(IEnumerable<MenuRequest> requests, bool on)
    {
        var change = new MenuChange();
        var wrote = false;
        foreach (var request in requests)
        {
            try
            {
                var current = system.Read(request.Switch);
                change.States[request.Switch] = current;
                if (current is null)
                {
                    // Turning on an entry that is gone needs nothing. Turning off a listed one has nothing to act on.
                    if (on || request.IsOn is null) change.RequiresRescan = true;
                    else Fail(change, Stale);
                    continue;
                }
                if (request.IsOn is { } listed && listed != current.IsOn ||
                    request.Target is { } target && !target.Equals(current.Target, StringComparison.OrdinalIgnoreCase))
                {
                    Fail(change, Stale);
                    continue;
                }
                if (current.IsOn == on) continue;
                // PowerDesk's own value can always be removed, even if a setting for all users now hides the entry as well.
                // Undo can always hide a command again as another tool had, even if double-click has run it since.
                var restores = on ? current.IsOurs : request.Switch is { Kind: MenuSwitchKind.Command, Original: not null };
                if (current.IsLocked && !restores)
                {
                    if (request.IsOn is null) change.RequiresRescan = true;
                    else Fail(change, on ? Overruled : Stale);
                    continue;
                }

                wrote = true;
                system.Write(request.Switch, on, request.Name);
                var after = system.Read(request.Switch);
                change.States[request.Switch] = after;
                // Turning on the last trace of an uninstalled entry leaves nothing to read.
                if (after is null) change.RequiresRescan = true;
                if (after is null ? on : after.IsOn == on) change.Changed.Add(request.Switch with { Original = current.Original });
                else Fail(change, after is { IsLocked: true, IsOurs: false } ? Overruled : Unverified);
                // Another tool can have blocked an extension since it was covered here. Only a scan tells whether Explorer still hides it.
                if (on && request.Switch.Kind == MenuSwitchKind.Handler && after is not null &&
                    system.Read(new(MenuSwitchKind.Component, string.Empty, after.Target)) is { IsOn: false }) change.RequiresRescan = true;
            }
            catch (Exception ex)
            {
                log.Warn($"Menu change: {ex.Message}");
                Fail(change, ex is UnauthorizedAccessException or SecurityException
                    ? "Windows denied the change to your account's settings." : ex.Message);
            }
        }
        if (wrote)
            try { system.NotifyChanged(); }
            catch (Exception ex) { log.Warn($"Notify Explorer: {ex.Message}"); }
        return change;
    }

    private static void Fail(MenuChange change, string message)
    {
        change.Error ??= message;
        change.RequiresRescan = true;
    }
}
