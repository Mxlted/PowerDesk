using System.IO;

namespace PowerDesk.Core.Storage;

internal enum ResetState { Blocked, Incomplete, Complete }

internal sealed record ResetResult(ResetState State, string Message, Exception? Error = null)
{
    public bool MustExit => State != ResetState.Blocked;
}

internal static class DataReset
{
    // Check the whole tree before touching the Run entry or removing the first file.
    // A later sharing or permission change is still possible. Never save over a partial reset.
    internal static ResetResult Run(string root, Action removeStartup, Func<bool> hasStartup)
    {
        (string Path, long Size, DateTime Modified)[] files;
        try
        {
            if (!Path.IsPathFullyQualified(root)) throw new IOException("The data folder is unavailable.");
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!Directory.Exists(root) || Path.GetDirectoryName(root) is null)
                throw new IOException("The data folder is unavailable.");
            files = EnumerateFiles(root).Select(file =>
            {
                if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                    throw new IOException($"Read-only file: {Path.GetRelativePath(root, file)}");
                using var check = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
                return (file, check.Length, File.GetLastWriteTimeUtc(file));
            }).ToArray();
        }
        catch (Exception ex)
        {
            return new(ResetState.Blocked, $"Reset stopped before making changes. {ex.Message}", ex);
        }

        try
        {
            removeStartup();
            if (hasStartup()) throw new IOException("PowerDesk still has a startup entry.");
        }
        catch (Exception ex)
        {
            return new(ResetState.Blocked, "Could not confirm removal from Windows startup. " +
                "No files were deleted. Check the startup setting before retrying.", ex);
        }

        var deleted = 0;
        try
        {
            foreach (var (file, size, modified) in files)
            {
                // A folder can be exchanged for a link while registration is being cleared.
                for (var parent = Path.GetDirectoryName(file); parent is not null; parent = Path.GetDirectoryName(parent))
                {
                    CheckForLink(parent);
                    if (parent.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
                }
                CheckForLink(file);
                var current = new FileInfo(file);
                if (current.Length != size || current.LastWriteTimeUtc != modified)
                    throw new IOException($"File changed during reset: {Path.GetRelativePath(root, file)}");
                File.Delete(file);
                deleted++;
            }
            if (EnumerateFiles(root).FirstOrDefault() is { } extra)
                throw new IOException($"File still present: {Path.GetRelativePath(root, extra)}");
            if (hasStartup()) throw new IOException("The Windows startup entry reappeared.");
            return new(ResetState.Complete, "Local data reset.");
        }
        catch (Exception ex)
        {
            return new(deleted == 0 ? ResetState.Blocked : ResetState.Incomplete,
                $"Reset incomplete. Removed {deleted} of {files.Length} files after clearing Windows startup. {ex.Message}", ex);
        }
    }

    private static FileAttributes CheckForLink(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Move the link out of the data folder before resetting: {path}");
        return attributes;
    }

    private static IEnumerable<string> EnumerateFiles(string path)
    {
        if ((CheckForLink(path) & FileAttributes.Directory) == 0)
        {
            yield return path;
            yield break;
        }
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            foreach (var file in EnumerateFiles(entry))
                yield return file;
    }
}
