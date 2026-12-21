using System.ComponentModel;
using System.Diagnostics;
using PowerDesk.Core.Logging;

namespace PowerDesk.Core.Services;

internal enum InstanceResult { Acquired, Activated, Unavailable, TimedOut }
internal enum RelaunchResult { Started, Cancelled, Failed }

/// <summary>The UI thread owns the mutex from startup through the last shutdown write.</summary>
internal sealed class SingleInstance(string name, ILogger log) : IDisposable
{
    private Mutex? _mutex;
    private EventWaitHandle? _activation;
    private RegisteredWaitHandle? _listener;
    private string ActivationName => name + ".Activate";

    public InstanceResult Acquire(TimeSpan timeout, Action activate)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Mutex? candidate = null;
            try
            {
                candidate = new Mutex(true, name + ".SingleInstance", out var created);
                if (!created)
                {
                    if (timeout == TimeSpan.Zero) return SignalOwner();
                    if (!WaitForOwner(candidate, timeout - clock.Elapsed)) return InstanceResult.TimedOut;
                }
                _mutex = candidate;
                candidate = null;
                break;
            }
            catch (UnauthorizedAccessException) when (clock.Elapsed < timeout)
            {
                // An elevated predecessor can deny access until it exits.
                Thread.Sleep(100);
            }
            catch (Exception ex)
            {
                log.Warn($"Single-instance mutex unavailable: {ex.Message}");
                return timeout == TimeSpan.Zero ? SignalOwner() : InstanceResult.Unavailable;
            }
            finally { candidate?.Dispose(); }
        }

        try
        {
            _activation = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationName);
            _listener = ThreadPool.RegisterWaitForSingleObject(_activation, (_, _) => activate(),
                null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex) { log.Warn($"Activation listener unavailable: {ex.Message}"); }
        return InstanceResult.Acquired;
    }

    private static bool WaitForOwner(Mutex mutex, TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return false;
        try { return mutex.WaitOne(remaining); }
        catch (AbandonedMutexException) { return true; } // WaitOne transferred ownership.
    }

    private InstanceResult SignalOwner()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ActivationName, out var signal)) return InstanceResult.Unavailable;
            using (signal) return signal.Set() ? InstanceResult.Activated : InstanceResult.Unavailable;
        }
        catch (Exception ex)
        {
            log.Warn($"Activation unavailable: {ex.Message}");
            return InstanceResult.Unavailable;
        }
    }

    // The child waits on the same mutex. A failed launch or cancelled UAC prompt
    // leaves both the lock and the activation listener exactly as they were.
    public RelaunchResult Relaunch(bool elevated, Func<ProcessStartInfo, Process?> start)
    {
        if (_mutex is null) return RelaunchResult.Failed;
        try
        {
            var path = Environment.ProcessPath ?? throw new InvalidOperationException("Executable path unavailable.");
            var info = new ProcessStartInfo(path, App.RelaunchArg) { UseShellExecute = true };
            if (elevated) info.Verb = "runas";
            using var process = start(info);
            if (process is not null) return RelaunchResult.Started;
            log.Warn("Relaunch did not start a process.");
            return RelaunchResult.Failed;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            log.Info("Relaunch cancelled.");
            return RelaunchResult.Cancelled;
        }
        catch (Exception ex)
        {
            log.Error("Relaunch failed", ex);
            return RelaunchResult.Failed;
        }
    }

    public void Dispose()
    {
        _listener?.Unregister(null);
        _listener = null;
        _activation?.Dispose();
        _activation = null;
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        _mutex = null;
    }
}
