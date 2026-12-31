using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PowerDesk.Core.Logging;

namespace PowerDesk.Core.Storage;

/// <summary>
/// Stages settings beside the destination. A failed load protects that file from
/// automatic saves, including the saves performed when Windows signs out.
/// </summary>
public sealed class JsonStorageService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        RespectNullableAnnotations = true,
    };

    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _readOnly = new(StringComparer.OrdinalIgnoreCase);
    private bool _reset;

    // The shell reads this once all settings have loaded.
    internal IReadOnlyCollection<string> ReadOnlyPaths => _readOnly;

    public JsonStorageService(ILogger log) => _log = log;

    internal ResetResult Reset(string root, Action removeStartup, Func<bool> hasStartup)
    {
        if (!_gate.Wait(0))
            return new(ResetState.Blocked, "PowerDesk is reading or saving settings. Try again in a moment.");
        try
        {
            var result = DataReset.Run(root, removeStartup, hasStartup);
            _reset |= result.MustExit;
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task<T> LoadAsync<T>(string path, Func<T> factory, Func<T, bool>? isValid = null) where T : class
    {
        path = Path.GetFullPath(path);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (primary, state) = await ReadAsync(path, isValid).ConfigureAwait(false);
            if (primary is not null)
            {
                _readOnly.Remove(path);
                return primary;
            }

            // Older builds could leave a .bak during a replacement. Prefer the more recent staged file.
            var firstRun = state == ReadState.Missing;
            foreach (var candidate in new[] { path + ".tmp", path + ".bak" })
            {
                var (recovered, candidateState) = await ReadAsync(candidate, isValid).ConfigureAwait(false);
                firstRun &= candidateState == ReadState.Missing;
                if (recovered is null) continue;

                // Promote before another save can truncate the only readable copy.
                if (state != ReadState.Unavailable && TryRestore(candidate, path, state))
                    _readOnly.Remove(path);
                else
                    _readOnly.Add(path);
                return recovered;
            }
            if (firstRun) _readOnly.Remove(path);
            else _readOnly.Add(path);
            return factory();
        }
        finally { _gate.Release(); }
    }

    /// <param name="flush">Waits until the data is on the disk itself, for a save that something irreversible depends on.</param>
    public async Task<bool> SaveAsync<T>(string path, T value, bool flush = false)
    {
        try
        {
            path = Path.GetFullPath(path);
            // Snapshot mutable view-model data on the caller's thread before waiting for other writes.
            ArgumentNullException.ThrowIfNull(value);
            var json = JsonSerializer.Serialize(value, Options);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_reset) return false;
                if (_readOnly.Contains(path))
                {
                    _log.Warn($"Skipped save to protect unreadable settings: {path}");
                    return false;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
                if (flush) FlushToDisk(tmp);
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null, ignoreMetadataErrors: true); }
                    catch (PlatformNotSupportedException) { File.Move(tmp, path, overwrite: true); }
                }
                else File.Move(tmp, path);
                if (flush) FlushToDisk(path); // Now the new name as well.
                return true;
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex)
        {
            _log.Error($"Save failed for {path}: {ex.Message}", ex);
            return false;
        }
    }

    private static void FlushToDisk(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite);
        RandomAccess.FlushToDisk(file);
    }

    private enum ReadState { Valid, Missing, Invalid, Unavailable }

    private async Task<(T? Value, ReadState State)> ReadAsync<T>(string path, Func<T, bool>? isValid) where T : class
    {
        try
        {
            // File.Exists also returns false for access errors. Only a missing file is a clean first run.
            var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            var value = JsonSerializer.Deserialize<T>(json, Options);
            if (value is null || isValid?.Invoke(value) == false)
                throw new JsonException("Invalid settings data.");
            return (value, ReadState.Valid);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, ReadState.Missing);
        }
        catch (Exception ex)
        {
            _log.Warn($"Read failed for {path}: {ex.Message}");
            return (null, ex is JsonException ? ReadState.Invalid : ReadState.Unavailable);
        }
    }

    private bool TryRestore(string candidate, string path, ReadState state)
    {
        try
        {
            if (state == ReadState.Missing) File.Move(candidate, path);
            else File.Replace(candidate, path, $"{path}.unreadable-{Guid.NewGuid():N}");
            _log.Warn($"Recovered settings from {candidate}.");
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not restore {candidate}: {ex.Message}");
            return false;
        }
    }
}
