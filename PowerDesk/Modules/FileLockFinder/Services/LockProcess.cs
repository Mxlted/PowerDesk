using System.Diagnostics;

namespace PowerDesk.Modules.FileLockFinder.Services;

internal interface ILockProcess : IDisposable
{
    int Id { get; }
    DateTime? StartTimeUtc { get; }
    Task StopAsync(CancellationToken timeout);
}

internal sealed class LockProcess(int pid) : ILockProcess
{
    private readonly Process _process = Process.GetProcessById(pid);

    public int Id => _process.Id;

    public DateTime? StartTimeUtc
    {
        get
        {
            // Keep the handle open from the identity check through exit. Otherwise
            // Process can open separate, short-lived handles by PID for each call.
            _ = _process.SafeHandle;
            return _process.StartTime.ToUniversalTime();
        }
    }

    public Task StopAsync(CancellationToken timeout)
    {
        _process.Kill(entireProcessTree: false);
        return _process.WaitForExitAsync(timeout);
    }

    public void Dispose() => _process.Dispose();
}
