using System;
using System.Collections.Generic;
using System.Linq;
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

    /// <summary>The key of one registration with everything under it, or null when it is not there.</summary>
    MenuKeyCopy? Copy(bool forEveryone, string path);
    void Delete(MenuKeyCopy copy);
    /// <summary>For every user, this takes only a copy that Delete was given. Other programs can change the file that copies are saved in.</summary>
    void Restore(MenuKeyCopy copy);
    /// <summary>Everything in a copy is there again, so Restore does not have to know it any more.</summary>
    void Forget(MenuKeyCopy copy);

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

/// <summary>One entry that is about to be deleted: a copy of its keys, and PowerDesk's own block on it if there is one.</summary>
internal sealed record MenuRemoval(MenuEntry Entry, IReadOnlyList<MenuKeyCopy> Keys, IReadOnlyList<MenuSwitch> Blocks);

internal sealed class MenuChange
{
    /// <summary>The latest state of each switch that was read. Null means nothing is registered there any more.</summary>
    public Dictionary<MenuSwitch, MenuSwitchState?> States { get; } = [];
    /// <summary>The switches that were written and then read back in the requested state.</summary>
    public List<MenuSwitch> Changed { get; } = [];
    /// <summary>The keys that were deleted or put back.</summary>
    public List<MenuKeyCopy> Keys { get; } = [];
    /// <summary>A key was not put back, because the app has registered something newer since.</summary>
    public bool KeptNewer { get; set; }
    public bool IsEmpty => Changed.Count == 0 && Keys.Count == 0;
    public string? Error { get; set; }
    public bool RequiresRescan { get; set; }
}

/// <summary>Every change, including bulk changes, deletions, undo and restore, is checked before the write and read back after it.</summary>
internal sealed class MenuController(ILogger log, IMenuSystem system)
{
    // The list is read again after any of these.
    internal const string Stale = "This entry changed outside PowerDesk. Check the updated list and try again.";
    internal const string Unverified = "Could not verify the change. The list now shows the current state.";
    internal const string Overruled = "A setting for every user of this PC hides this entry too, so it stays off.";
    internal const string Kept = "Windows did not allow this entry to be deleted, so it is still there.";
    internal const string Broken = "Windows stopped a deletion halfway. Put the entry back from History, then try again.";
    internal const string Altered = "Could not verify that PowerDesk saved this copy on this PC, so the entry was not put back.";

    public MenuChange Set(IEnumerable<MenuRequest> requests, bool on)
    {
        var change = new MenuChange();
        if (Apply(change, requests, on)) Notify();
        return change;
    }

    /// <summary>Returns whether anything was written.</summary>
    private bool Apply(MenuChange change, IEnumerable<MenuRequest> requests, bool on)
    {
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
                Fail(change, IsDenied(ex) ? "Windows denied the change to your account's settings." : ex.Message);
            }
        }
        return wrote;
    }

    private void Notify()
    {
        try { system.NotifyChanged(); }
        catch (Exception ex) { log.Warn($"Notify Explorer: {ex.Message}"); }
    }

    private static bool IsDenied(Exception ex) => ex is UnauthorizedAccessException or SecurityException;

    /// <param name="name">The entry it is about, when there are several.</param>
    private static void Fail(MenuChange change, string message, string? name = null)
    {
        change.Error ??= name is null ? message : $"{name}: {message}";
        change.RequiresRescan = true;
    }

    private static string? Among<T>(IReadOnlyCollection<T> all, MenuEntry entry) => all.Count > 1 ? entry.Name : null;

    // ---------------------------------------------------------------- Deleting

    /// <summary>
    /// Copies everything that deleting these entries removes. Scans again first and leaves out an entry that is no longer
    /// what the list shows, such as one whose app was installed again.
    /// </summary>
    public IReadOnlyList<MenuRemoval> Prepare(IReadOnlyList<MenuEntry> entries, MenuChange change)
    {
        var removals = new List<MenuRemoval>();
        ILookup<string, MenuEntry> current;
        try { current = system.Scan().Entries.ToLookup(e => e.Id); }
        catch (Exception ex)
        {
            log.Error("Menu scan before deleting", ex);
            Fail(change, "Could not check what is there now, so nothing was deleted.");
            return removals;
        }
        foreach (var listed in entries)
        {
            if (current[listed.Id].FirstOrDefault() is not { } now || !IsStill(listed, now))
            {
                Fail(change, Stale, Among(entries, listed));
                continue;
            }
            try
            {
                var keys = now.Locations.Where(l => l.KeyPath.Length > 0).SelectMany(Copies).ToList();
                var blocks = now.Locations.Where(l => l is { IsOurs: true, Switch.Kind: MenuSwitchKind.Component })
                    .Select(l => l.Switch!).Distinct().Select(s => s with { Original = system.Read(s)?.Original }).ToList();
                removals.Add(new(now, keys, blocks));
            }
            catch (Exception ex)
            {
                log.Warn($"Menu backup: {ex.Message}");
                Fail(change, "Could not copy this entry for undo, so it is still there.", Among(entries, listed));
            }
        }
        return removals;
    }

    private IEnumerable<MenuKeyCopy> Copies(MenuLocation location)
    {
        var shared = system.Copy(true, location.KeyPath);
        if (location.ForEveryone && shared is not null) yield return shared;
        if (system.Copy(false, location.KeyPath) is { } mine) yield return mine with { HadShared = shared is not null };
    }

    private static bool IsStill(MenuEntry listed, MenuEntry now)
    {
        // A change made here since the scan can have added the user's own key, but a machine-wide one was not in the warning.
        return now.KeepReason is null && (now.IsMissing || !listed.IsMissing) && (listed.ForEveryone || !now.ForEveryone) &&
            Parts(listed).SetEquals(Parts(now));

        static HashSet<(string, string)> Parts(MenuEntry entry) => entry.Locations.Select(l => (l.KeyPath, l.Target)).ToHashSet();
    }

    /// <summary>Deletes what <see cref="Prepare"/> copied. The keys of one entry all go, or are put back. Returns the entries that went.</summary>
    public IReadOnlyList<MenuEntry> Delete(IReadOnlyList<MenuRemoval> removals, MenuChange change)
    {
        change.RequiresRescan = true;
        var deleted = new List<MenuEntry>();
        foreach (var (entry, keys, blocks) in removals)
        {
            var begun = new List<MenuKeyCopy>();
            try
            {
                // The machine's keys go first. If Windows keeps them, a mark that hides the entry is still in the user's.
                foreach (var key in keys.OrderByDescending(k => k.ForEveryone))
                {
                    if (!key.Matches(system.Copy(key.ForEveryone, key.Path))) throw new InvalidOperationException(Stale);
                    begun.Add(key);
                    system.Delete(key);
                    if (system.Copy(key.ForEveryone, key.Path) is not null) throw new InvalidOperationException(Unverified);
                }
                foreach (var block in blocks)
                {
                    system.Write(block, on: true, entry.Name);
                    if (system.Read(block) is { IsOurs: true }) throw new InvalidOperationException(Unverified);
                }
                change.Keys.AddRange(begun);
                change.Changed.AddRange(blocks);
                deleted.Add(entry);
            }
            catch (Exception ex)
            {
                log.Warn($"Menu delete: {ex.Message}");
                var lost = begun.Where(key => !TryPutBack(key)).ToList();
                if (lost.Count > 0) deleted.Add(entry);
                change.Keys.AddRange(lost); // These stay in the history, so undo can try again.
                Fail(change, lost.Count > 0 ? Broken : IsDenied(ex) ? Kept : ex.Message, Among(removals, entry));
            }
        }
        Notify();
        return deleted;
    }

    /// <summary>Undoes a deletion.</summary>
    public MenuChange PutBack(IEnumerable<MenuKeyCopy> keys, IEnumerable<MenuRequest> blocks)
    {
        var change = new MenuChange { RequiresRescan = true };
        Apply(change, blocks, on: false);
        // The user's keys come first, so that an entry that was off never shows in between.
        foreach (var key in keys.OrderBy(k => k.ForEveryone))
        {
            try
            {
                if (PutBack(key)) change.Keys.Add(key);
                else change.KeptNewer = true;
            }
            catch (Exception ex)
            {
                log.Warn($"Menu undo: {ex.Message}");
                // Trying again can only help with what failed for another reason, so that is the one to report.
                if (change.Error == Altered) change.Error = null;
                Fail(change, IsDenied(ex) ? "Windows did not allow all of it to be put back. It is still in History, so you can try again." : ex.Message);
            }
        }
        Notify();
        return change;
    }

    private bool TryPutBack(MenuKeyCopy key)
    {
        try { return PutBack(key, justDeleted: true); }
        catch (Exception ex)
        {
            log.Warn($"Menu delete, putting back: {ex.Message}");
            return false;
        }
    }

    /// <summary>Returns false when something newer is registered in place of a key, such as a later version of the app. That one stays as it is.</summary>
    /// <param name="justDeleted">Another program can have added keys in that moment. Those can stay next to what was there before.</param>
    private bool PutBack(MenuKeyCopy key, bool justDeleted = false)
    {
        var now = Current();
        if (!key.Matches(now))
        {
            if (now is not null && !key.Covers(now)) return false;
            // The app can be back for every user instead. The user's old key would win over that one.
            if (!key.ForEveryone && !key.HadShared && system.Copy(true, key.Path) is not null) return false;
            system.Restore(key);
            if (!key.Matches(Current())) throw new InvalidOperationException(Unverified);
        }
        // The entry is back whether or not this works, and what it leaves behind does no harm.
        try { system.Forget(key); }
        catch (Exception ex) { log.Warn($"Menu undo, clearing up: {ex.Message}"); }
        return true;

        MenuKeyCopy? Current()
        {
            var copy = system.Copy(key.ForEveryone, key.Path);
            return justDeleted ? copy?.Within(key) : copy;
        }
    }
}
