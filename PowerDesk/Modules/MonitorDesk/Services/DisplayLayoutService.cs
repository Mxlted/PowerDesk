using PowerDesk.Modules.MonitorDesk.Models;

namespace PowerDesk.Modules.MonitorDesk.Services;

internal interface IDisplayApi
{
    IReadOnlyList<MonitorInfo> Read();
    int Stage(MonitorLayoutDisplay display);
    int Commit();
}

internal enum LayoutOutcome { Applied, Failed, RestartRequired, RecoveryRequired }
internal sealed record LayoutResult(LayoutOutcome Outcome, string Message, IReadOnlyList<MonitorInfo>? Readback = null);

internal sealed class DisplayLayoutService(IDisplayApi api)
{
    private const int DispChangeSuccessful = 0;
    private const int DispChangeRestart = 1;

    public IReadOnlyList<MonitorInfo> Read() => api.Read();

    public LayoutResult ApplyPositions(IReadOnlyList<MonitorLayoutDisplay> before, IReadOnlyList<MonitorLayoutDisplay> target)
    {
        var staged = false;
        var commitAttempted = false;
        var restart = false;
        var step = "Could not check the connected displays";
        try
        {
            var current = api.Read();
            var problem = MonitorLayoutLogic.Difference(before, current)
                ?? MonitorLayoutLogic.Difference(target, current, comparePositions: false)
                ?? MonitorLayoutLogic.Validate(target).FirstOrDefault();
            if (problem is not null)
                return new(LayoutOutcome.Failed, $"Nothing was applied. {problem} Review the layout and try again.");

            foreach (var display in target.OrderByDescending(d => d.IsPrimary))
            {
                step = $"Could not stage {display.DeviceName}";
                var code = api.Stage(display);
                if (code is not (DispChangeSuccessful or DispChangeRestart))
                {
                    var message = $"{step} ({DisplayChangeMessage(code)}).";
                    return staged ? Rollback(before, message, commitAttempted) : new(LayoutOutcome.Failed, message);
                }
                staged = true;
                restart |= code == DispChangeRestart;
            }

            step = "Display check before commit failed";
            if (MonitorLayoutLogic.Difference(before, api.Read()) is { } changed)
                throw new InvalidOperationException(changed);

            step = "Could not commit the display layout";
            commitAttempted = true;
            var result = api.Commit();
            if (result is not (DispChangeSuccessful or DispChangeRestart))
                return Rollback(before, $"{step} ({DisplayChangeMessage(result)}).", commitAttempted);
            if (restart || result == DispChangeRestart)
                return new(LayoutOutcome.RestartRequired, "Windows requires a restart for this layout. The change is pending.");
        }
        catch (Exception ex)
        {
            var failure = $"{step}. {ex.Message}";
            return staged ? Rollback(before, failure, commitAttempted) : new(LayoutOutcome.Failed, failure);
        }

        // A successful return code is not proof of the new positions. If something else
        // changed after commit, let the user review the actual arrangement before restoring.
        var mismatch = Verify(target, out var readback);
        return mismatch is null
            ? new(LayoutOutcome.Applied, string.Empty, readback)
            : new(LayoutOutcome.RecoveryRequired, $"Could not verify the applied layout. {mismatch} Review the displays before restoring.", readback);
    }

    private LayoutResult Rollback(IReadOnlyList<MonitorLayoutDisplay> before, string failure, bool commitAttempted)
    {
        var problems = new List<string>();
        try
        {
            // A primary change can affect offsets on displays that were not yet staged.
            // Never commit a partial recovery or write through a changed device mapping.
            var current = api.Read();
            // Before the first commit any visible move came from outside this request.
            // A failed commit itself may already have changed some of the positions.
            if (MonitorLayoutLogic.Difference(before, current, comparePositions: !commitAttempted) is { } changed)
                return Recovery(failure, changed);
            var baseline = MonitorLayoutLogic.BuildTargetLayout(current, []);

            foreach (var display in before.OrderByDescending(d => d.IsPrimary))
            {
                try
                {
                    var code = api.Stage(display);
                    if (code != DispChangeSuccessful)
                        problems.Add($"Could not restore {display.DeviceName} ({DisplayChangeMessage(code)}).");
                }
                catch (Exception ex)
                {
                    problems.Add($"Could not restore {display.DeviceName}. {ex.Message}");
                }
            }
            if (problems.Count != 0) return Recovery(failure, string.Join(" ", problems));
            if (MonitorLayoutLogic.Difference(baseline, api.Read()) is { } drift)
                return Recovery(failure, drift);

            var result = api.Commit();
            if (result != DispChangeSuccessful)
                return Recovery(failure, $"Rollback commit failed ({DisplayChangeMessage(result)}).");

            var mismatch = Verify(before, out var readback);
            if (mismatch is not null) return Recovery(failure, mismatch);
            return new(LayoutOutcome.Failed, $"{failure} Rolled back to the previous layout.", readback);
        }
        catch (Exception ex)
        {
            return Recovery(failure, ex.Message);
        }
    }

    private static LayoutResult Recovery(string failure, string detail)
        => new(LayoutOutcome.RecoveryRequired,
            $"{failure} Rollback failed. {detail} Settings may still be pending. Check Display settings or retry Restore previous.");

    private string? Verify(IReadOnlyList<MonitorLayoutDisplay> expected, out IReadOnlyList<MonitorInfo>? readback)
    {
        readback = null;
        try
        {
            readback = api.Read();
            return MonitorLayoutLogic.Difference(expected, readback);
        }
        catch (Exception ex) { return $"Could not read back the displays. {ex.Message}"; }
    }

    /// <summary>Maps DISP_CHANGE_* return codes to readable text (see winuser.h).</summary>
    internal static string DisplayChangeMessage(int code) => code switch
    {
        DispChangeSuccessful => "the change succeeded",
        DispChangeRestart => "the computer must be restarted for the change to take effect",
        -1 => "the display driver failed the requested mode",
        -2 => "the requested mode is not supported",
        -3 => "the settings could not be written to the registry",
        -4 => "bad flags were supplied",
        -5 => "bad parameters were supplied (positions may overlap or leave gaps)",
        -6 => "the settings conflict with DualView",
        _ => $"error {code}",
    };
}
