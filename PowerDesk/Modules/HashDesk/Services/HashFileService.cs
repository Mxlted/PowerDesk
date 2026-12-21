using System.IO;
using PowerDesk.Core.Logging;
using PowerDesk.Modules.HashDesk.Models;

namespace PowerDesk.Modules.HashDesk.Services;

internal sealed class HashFileService(ILogger log, Func<string, Stream>? open = null)
{
    internal const int MaxChecksumBytes = 64 * 1024;

    internal sealed record PreparedDrop(List<string> Files, HashDeskLogic.ChecksumEntry? Checksum, string? Target,
        string Note, bool HasWarning);

    // Open and enumerate on the worker too. Even a metadata read can block on a slow drive.
    internal Task<PreparedDrop> PrepareAsync(IEnumerable<string>? paths, CancellationToken token) => Task.Run(async () =>
    {
        var drop = HashDeskLogic.ExpandDropPaths(paths, File.Exists, Directory.Exists,
            dir => TopLevelFiles(dir, token), token: token);
        var notes = new List<string>();
        var warning = false;
        HashDeskLogic.ChecksumEntry? checksum = null;
        string? target = null;
        if (drop.SelectedChecksum is { } path)
        {
            (checksum, var error) = await ReadChecksumAsync(path, token);
            token.ThrowIfCancellationRequested();
            if (error is not null) Warn(error);
            if (checksum is not null)
            {
                notes.Add($"Loaded the expected hash from {Path.GetFileName(path)}.");
                if (checksum.FileName is { } fileName)
                {
                    target = QueueSibling(drop, path, fileName);
                    if (target is null) Warn("The named file was unavailable or outside the selection.");
                }
            }
            var skipped = drop.ChecksumFiles.Count - 1;
            if (skipped > 0)
                notes.Add(skipped == 1 ? "Skipped 1 other checksum file." : $"Skipped {skipped} other checksum files.");
        }

        if (drop.Truncated) Warn($"Only the first {HashDeskLogic.MaxFolderFiles} files per folder were included.");
        if (drop.Ignored > 0)
            Warn(drop.Ignored == 1 ? "Could not fully read 1 dropped item." : $"Could not fully read {drop.Ignored} dropped items.");
        if (drop.Files.Count == 0 && notes.Count == 0)
            Warn(drop.FoldersExpanded == 0 ? "No files were selected." : "No top-level files found in the dropped folders.");
        token.ThrowIfCancellationRequested();
        return new PreparedDrop(drop.Files, checksum, target, string.Join(" ", notes), warning);

        void Warn(string text)
        {
            warning = true;
            notes.Add(text);
        }
    }, token);

    private static IEnumerable<string> TopLevelFiles(string directory, CancellationToken token)
    {
        // Check cancellation even in a folder containing only subdirectories.
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (entry is FileInfo) yield return entry.FullName;
        }
    }

    private async Task<(HashDeskLogic.ChecksumEntry? Entry, string? Error)> ReadChecksumAsync(string path, CancellationToken token)
    {
        var name = Path.GetFileName(path);
        try
        {
            using var stream = Open(path, FileShare.Read);
            token.ThrowIfCancellationRequested();
            if (stream.Length > MaxChecksumBytes) return (null, $"{name} exceeds the 64 KB checksum limit.");
            using var reader = new StreamReader(stream);
            var content = await reader.ReadToEndAsync(token);
            token.ThrowIfCancellationRequested();
            var entry = HashDeskLogic.ParseChecksumFile(content);
            return entry is null ? (null, $"No SHA256, SHA1 or MD5 digest found in {name}.") : (entry, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            log.Error($"Read checksum file: {path}", ex);
            return (null, $"Could not read {name}.");
        }
    }

    private static string? QueueSibling(HashDeskLogic.DropExpansion drop, string checksum, string name)
    {
        if (name.StartsWith("./", StringComparison.Ordinal) || name.StartsWith(@".\", StringComparison.Ordinal))
            name = name[2..];
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || HashDeskLogic.IsChecksumFile(name))
            return null;

        var sibling = Path.Combine(Path.GetDirectoryName(checksum) ?? string.Empty, name);
        if (drop.Files.Contains(sibling, StringComparer.OrdinalIgnoreCase)) return sibling;
        // A checksum discovered in a folder must never expand the folder past its limit.
        if (drop.ExplicitChecksum is null || !File.Exists(sibling)) return null;
        drop.Files.Insert(0, sibling);
        return sibling;
    }

    internal Task<HashResult> ComputeFileAsync(string path, CancellationToken token, IProgress<double> progress)
        => Task.Run(async () =>
        {
            using var stream = Open(path, FileShare.ReadWrite | FileShare.Delete);
            token.ThrowIfCancellationRequested();
            var length = stream.Length;
            var hashes = await HashDeskLogic.ComputeStreamAsync(stream, length, token, progress);
            return new HashResult
            {
                FilePath = path,
                SizeBytes = length,
                Sha256 = hashes.Sha256,
                Sha1 = hashes.Sha1,
                Md5 = hashes.Md5,
            };
        }, token);

    private Stream Open(string path, FileShare share) => open?.Invoke(path) ??
        new FileStream(path, FileMode.Open, FileAccess.Read, share, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
}
