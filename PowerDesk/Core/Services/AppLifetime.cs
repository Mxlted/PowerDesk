using PowerDesk.Core.Logging;
using PowerDesk.Core.Navigation;

namespace PowerDesk.Core.Services;

/// <summary>Serializes lifecycle transitions on the UI thread. Individual tools load independently.</summary>
internal sealed class AppLifetime(ILogger log)
{
    private IReadOnlyList<ToolItem> _tools = [];
    private TaskCompletionSource? _shutdown;
    public bool StartupComplete { get; private set; }
    public bool IsStopping => _shutdown is not null;

    public async Task StartAsync(ToolNavigation navigation, Action<string> onReady)
    {
        if (IsStopping) return;
        _tools = navigation.Tools;
        await Task.WhenAll(_tools.Select(StartToolAsync));
        StartupComplete = !IsStopping;

        async Task StartToolAsync(ToolItem tool)
        {
            if (IsStopping) return;
            try
            {
                await tool.Module.InitializeAsync();
                if (IsStopping) return;
                tool.CompleteStartup(true);
                if (tool.StartupNote is not null) log.Warn($"{tool.Module.Id}: {tool.StartupNote}");
            }
            catch (Exception ex)
            {
                log.Error($"Module init failed: {tool.Module.Id}", ex);
                if (IsStopping) return;
                tool.CompleteStartup(false);
            }
            onReady(tool.Module.Id);
        }
    }

    // A session ending during a normal close must wait for those same saves. Start the
    // shell write first so a slow tool never prevents placement and last page from being queued.
    public Task StopAsync(Func<Task<bool>>? saveSettings)
    {
        if (_shutdown is not null) return _shutdown.Task;
        // Publish the shared task before invoking callbacks that could re-enter shutdown.
        _shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = StopAllAsync();
        return _shutdown.Task;

        async Task StopAllAsync()
        {
            try
            {
                var work = new List<Task> { SaveShellAsync() };
                foreach (var tool in _tools) work.Add(StopToolAsync(tool));
                await Task.WhenAll(work);
            }
            catch (Exception ex) { log.Error("PowerDesk shutdown", ex); }
            finally { _shutdown.SetResult(); }
        }

        async Task SaveShellAsync()
        {
            if (saveSettings is null) return;
            try
            {
                if (!await saveSettings()) log.Warn("Could not save shell settings on exit.");
            }
            catch (Exception ex) { log.Error("Shell shutdown", ex); }
        }

        async Task StopToolAsync(ToolItem tool)
        {
            try { await tool.Module.ShutdownAsync(saveSettings is not null && tool.CanOpen); }
            catch (Exception ex) { log.Error($"Module shutdown: {tool.Module.Id}", ex); }
        }
    }
}
