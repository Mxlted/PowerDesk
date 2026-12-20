using System;
using System.IO;
using System.Runtime.InteropServices;

namespace PowerDesk.Modules.HostProfiles.Services;

// A missing file is distinct from an existing zero-byte file. Decoding is for display only.
internal sealed class HostsSnapshot(byte[]? bytes)
{
    public byte[]? Bytes { get; } = bytes;
    public string Content { get; } = HostProfilesLogic.Decode(bytes);

    public bool Matches(byte[]? other) =>
        Bytes is null ? other is null : other is not null && Bytes.AsSpan().SequenceEqual(other);
}

internal sealed class HostsChangedException() : IOException("The hosts file changed outside PowerDesk.");

internal sealed record HostsWriteResult(string? BackupPath, bool ReadOnlyRestored = true);

/// <summary>
/// The only place that touches a hosts file on disk. The path is injectable so tests can point it at a temp file.
/// </summary>
internal sealed class HostsFileService
{
    public string HostsPath { get; }

    public HostsFileService(string? hostsPath = null)
    {
        HostsPath = string.IsNullOrWhiteSpace(hostsPath) ? HostProfilesLogic.DefaultHostsPath : hostsPath;
    }

    public HostsSnapshot Read() => new(ReadBytes());

    private byte[]? ReadBytes()
    {
        try { return File.ReadAllBytes(HostsPath); }
        catch (FileNotFoundException) { return null; }
    }

    public HostsWriteResult WriteWithBackup(HostsSnapshot expected, string? content, string backupDirectory, DateTime timestamp)
    {
        if (!expected.Matches(ReadBytes())) throw new HostsChangedException();
        return WriteStaged<HostsWriteResult>(Path.GetDirectoryName(HostsPath)!, HostProfilesLogic.EncodeForWrite(content), temp =>
        {
            if (expected.Bytes is null)
            {
                // Never replace a file that appeared after the initial check.
                try { File.Move(temp, HostsPath); }
                catch (IOException) when (File.Exists(HostsPath)) { throw new HostsChangedException(); }
                return new(null);
            }

            string backup;
            try { backup = SaveBackup(expected.Bytes, backupDirectory, timestamp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException("Backup failed. Check the backups folder. The hosts file was left unchanged.", ex);
            }
            return ReplaceExisting(temp, expected, backup);
        });
    }

    private HostsWriteResult ReplaceExisting(string temp, HostsSnapshot expected, string backup)
    {
        // Deny in-place writes during the final check and swap. Replace requires delete sharing,
        // so another process can still rename the file between these two Windows operations.
        using var source = OpenForReplacement();
        if (!expected.Matches(ReadBytes())) throw new HostsChangedException();

        var attributes = File.GetAttributes(HostsPath);
        var readOnly = attributes.HasFlag(FileAttributes.ReadOnly);
        if (readOnly) File.SetAttributes(HostsPath, attributes & ~FileAttributes.ReadOnly);
        var replaced = false;
        var restored = true;
        try
        {
            File.Replace(temp, HostsPath, destinationBackupFileName: null);
            replaced = true;
        }
        finally
        {
            if (readOnly)
            {
                try { File.SetAttributes(HostsPath, attributes); }
                catch (Exception ex) when (replaced && ex is IOException or UnauthorizedAccessException)
                {
                    restored = false;
                }
            }
        }
        return new(backup, restored);
    }

    private FileStream OpenForReplacement()
    {
        try { return File.Open(HostsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { throw new HostsChangedException(); }
    }

    private static string SaveBackup(byte[] original, string directory, DateTime timestamp)
    {
        Directory.CreateDirectory(directory);
        return WriteStaged(directory, original, temp =>
        {
            for (var number = 1; ; number++)
            {
                var path = Path.Combine(directory, HostProfilesLogic.BackupFileName(timestamp, number));
                try
                {
                    File.Move(temp, path);
                    return path;
                }
                catch (IOException) when (File.Exists(path)) { }
            }
        });
    }

    /// <summary>Returns the exported path, or null if the destination would bypass Apply.</summary>
    public string? Export(string path, string content)
    {
        var destination = Path.GetFullPath(path);
        if (destination.Equals(Path.GetFullPath(HostsPath), StringComparison.OrdinalIgnoreCase)) return null;
        return WriteStaged(Path.GetDirectoryName(destination)!, HostProfilesLogic.EncodeForWrite(content), temp =>
        {
            if (File.Exists(destination)) File.Replace(temp, destination, destinationBackupFileName: null);
            else File.Move(temp, destination);
            return destination;
        });
    }

    private static T WriteStaged<T>(string directory, byte[] bytes, Func<string, T> commit)
    {
        var temp = Path.Combine(directory, $".powerdesk.{Guid.NewGuid():N}.tmp");
        var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            return commit(temp);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    /// <summary>Flushes the Windows DNS resolver cache so new hosts entries take effect immediately.</summary>
    public static bool FlushDns() => DnsFlushResolverCache();

    [DllImport("dnsapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DnsFlushResolverCache();
}
