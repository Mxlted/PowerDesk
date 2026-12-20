using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using PowerDesk.Modules.FileLockFinder.Models;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace PowerDesk.Modules.FileLockFinder.Services;

public sealed class RestartManagerService
{
    private const int ErrorMoreData = 234;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;
    private const int CchRmSessionKey = 32; // sizeof(GUID) * 2 hex chars, plus the terminator below
    private const int MaxGetListAttempts = 5;

    public FileLockScanResult FindLockingProcesses(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) return new FileLockScanResult();
        var fullPath = Path.GetFullPath(path.Trim());
        var isFolder = (File.GetAttributes(fullPath) & FileAttributes.Directory) != 0;
        var (resources, scope) = isFolder
            ? CollectFolder(fullPath, token)
            : (new List<string> { fullPath }, new FileLockScanResult { ResourceCount = 1 });
        token.ThrowIfCancellationRequested();
        if (resources.Count == 0) return scope;

        // RmStartSession writes CCH_RM_SESSION_KEY characters plus a null terminator.
        var key = new StringBuilder(CchRmSessionKey + 1);
        var result = RmStartSession(out var handle, 0, key);
        if (result != 0) throw new Win32Exception(result, "RmStartSession failed.");

        try
        {
            token.ThrowIfCancellationRequested();
            result = RmRegisterResources(handle, (uint)resources.Count, resources.ToArray(), 0, null, 0, null);
            if (result != 0) throw new Win32Exception(result, "RmRegisterResources failed.");

            var processInfo = GetProcessList(handle, token);
            var list = new List<LockingProcessInfo>(processInfo.Length);
            var currentPid = Environment.ProcessId;
            foreach (var rm in processInfo)
            {
                token.ThrowIfCancellationRequested();
                list.Add(BuildProcessInfo(rm, currentPid));
            }

            token.ThrowIfCancellationRequested();
            return scope with { Processes = FileLockLogic.Dedupe(list) };
        }
        finally
        {
            RmEndSession(handle);
        }
    }

    /// <summary>
    /// Standard two-call pattern: ask for the size, then fetch. Because processes can start
    /// between the two calls, ERROR_MORE_DATA on the second call means "grow and retry".
    /// </summary>
    private static RM_PROCESS_INFO[] GetProcessList(uint handle, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        uint reasons = 0;
        uint count = 0;
        var result = RmGetList(handle, out var needed, ref count, null, ref reasons);
        if (result == 0) return [];
        if (result != ErrorMoreData) throw new Win32Exception(result, "RmGetList failed.");

        for (var attempt = 0; attempt < MaxGetListAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (needed == 0) return [];
            count = needed;
            var buffer = new RM_PROCESS_INFO[(int)count];
            result = RmGetList(handle, out needed, ref count, buffer, ref reasons);
            if (result == 0)
            {
                if (count == buffer.Length) return buffer;
                var trimmed = new RM_PROCESS_INFO[(int)count];
                Array.Copy(buffer, trimmed, (int)count);
                return trimmed;
            }
            if (result != ErrorMoreData) throw new Win32Exception(result, "RmGetList failed.");
        }
        throw new Win32Exception(ErrorMoreData, "The locking process list kept changing; try scanning again.");
    }

    private static IEnumerable<(string Path, FileAttributes Attributes)> ReadFolder(string path)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.None,
        };
        foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
            yield return (item.FullName, item.Attributes);
    }

    internal static (List<string> Files, FileLockScanResult Scope) CollectFolder(
        string root, CancellationToken token,
        Func<string, IEnumerable<(string Path, FileAttributes Attributes)>>? readFolder = null)
    {
        readFolder ??= ReadFolder;
        var files = new List<string>();
        var pending = new Queue<string>();
        var entries = 0;
        var unreadable = 0;
        var links = 0;
        pending.Enqueue(root);
        while (pending.TryDequeue(out var folder))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var (path, attributes) in readFolder(folder))
                {
                    token.ThrowIfCancellationRequested();
                    // Look ahead by one so a folder with exactly 512 files can still be complete.
                    if (++entries > FileLockLogic.MaxFolderEntries) return Finish(entryLimit: true);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if ((attributes & FileAttributes.ReparsePoint) != 0) links++;
                        else pending.Enqueue(path);
                    }
                    else
                    {
                        if (files.Count == FileLockLogic.MaxRegisteredResources) return Finish(fileLimit: true);
                        files.Add(path);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // MoveNext can fail after yielding some entries. Keep them and continue with siblings.
                unreadable++;
            }
        }
        return Finish();

        (List<string>, FileLockScanResult) Finish(bool fileLimit = false, bool entryLimit = false)
        {
            token.ThrowIfCancellationRequested();
            return (files, new FileLockScanResult
            {
                IsFolder = true,
                ResourceCount = files.Count,
                ResourceLimitReached = fileLimit,
                EntryLimitReached = entryLimit,
                UnreadableFolders = unreadable,
                SkippedLinks = links,
            });
        }
    }

    private static LockingProcessInfo BuildProcessInfo(RM_PROCESS_INFO rm, int currentPid)
    {
        var pid = rm.Process.dwProcessId;
        var appName = rm.strAppName ?? string.Empty;
        var serviceName = rm.strServiceShortName ?? string.Empty;
        string processName = appName;
        string mainWindowTitle = string.Empty;
        string path = string.Empty;
        DateTime? observedStartUtc = null;
        var restartManagerStartUtc = FileLockLogic.FileTimeToUtc(rm.Process.ProcessStartTime.dwHighDateTime, rm.Process.ProcessStartTime.dwLowDateTime);

        try
        {
            using var process = Process.GetProcessById(pid);
            observedStartUtc = process.StartTime.ToUniversalTime();
            if (FileLockLogic.SameStartTime(restartManagerStartUtc, observedStartUtc))
            {
                processName = process.ProcessName;
                try { mainWindowTitle = process.MainWindowTitle; } catch { }
                try { path = process.MainModule?.FileName ?? string.Empty; } catch { }
            }
        }
        catch
        {
            // Process already exited or access denied: fall back to what Restart Manager told us.
            observedStartUtc = null;
        }

        var risk = FileLockLogic.Classify(pid, string.IsNullOrWhiteSpace(processName) ? appName : processName,
            rm.ApplicationType == RM_APP_TYPE.RmCritical, currentPid);

        return new LockingProcessInfo
        {
            ProcessId = pid,
            ProcessName = processName,
            AppName = appName,
            ServiceName = rm.ApplicationType == RM_APP_TYPE.RmService ? serviceName : string.Empty,
            MainWindowTitle = mainWindowTitle,
            ProcessPath = path,
            Restartable = rm.bRestartable,
            SessionId = rm.TSSessionId,
            StartTimeUtc = restartManagerStartUtc,
            ObservedStartTimeUtc = observedStartUtc,
            IsCriticalSystemProcess = risk == ProcessRisk.Critical,
            IsCurrentProcess = risk == ProcessRisk.Self,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public FILETIME ProcessStartTime;
    }

    private enum RM_APP_TYPE
    {
        RmUnknownApp = 0,
        RmMainWindow = 1,
        RmOtherWindow = 2,
        RmService = 3,
        RmExplorer = 4,
        RmConsole = 5,
        RmCritical = 1000,
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
        public string strAppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)]
        public string strServiceShortName;

        public RM_APP_TYPE ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[] rgsFilenames,
        uint nApplications,
        RM_UNIQUE_PROCESS[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
        ref uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);
}
