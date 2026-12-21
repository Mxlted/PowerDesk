using System;
using System.Security.Principal;
using PowerDesk.Core.Services;

namespace PowerDesk.Core.Permissions;

public sealed class PermissionService
{
    // Token elevation does not change for the lifetime of the process, so we resolve once.
    private readonly Lazy<bool> _isAdmin;

    public PermissionService() : this(ComputeIsAdministrator) { }
    internal PermissionService(Func<bool> isAdmin) => _isAdmin = new(isAdmin);

    public bool IsAdministrator => _isAdmin.Value;

    private static bool ComputeIsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var p = new WindowsPrincipal(id);
            return p.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // Only the shell owns the instance lock and can hand it off to a new process.
    internal Func<RelaunchResult>? RelaunchHandler { get; set; }
    internal Action? ShutdownHandler { get; set; }

    public void RequestElevation(StatusService status)
    {
        if (IsAdministrator)
        {
            status.Set("Already running as administrator.", StatusKind.Info);
            return;
        }

        switch (RelaunchHandler?.Invoke())
        {
            case RelaunchResult.Started:
                ShutdownHandler?.Invoke();
                break;
            case RelaunchResult.Cancelled:
                status.Set("Elevation cancelled.", StatusKind.Warning);
                break;
            default:
                status.Set("Could not restart as administrator. Check the log in Settings.", StatusKind.Error);
                break;
        }
    }
}
