using PowerDesk.Modules.MonitorDesk.Models;

namespace PowerDesk.Modules.MonitorDesk.Services;

/// <summary>The preview, confirmation and Windows request all use the same resolved layout.</summary>
internal sealed record MonitorLayoutPlan(IReadOnlyList<MonitorLayoutDisplay> Target, string Preview, bool CanApply)
{
    private static MonitorLayoutPlan Blocked(string reason) => new([], reason, false);

    public static MonitorLayoutPlan ForPreset(MonitorLayoutPreset preset, IReadOnlyList<MonitorInfo> monitors)
    {
        if (preset.Displays.Count == 0) return Blocked("This layout contains no displays.");
        var notes = new List<string>();
        var pairs = MonitorLayoutLogic.MatchPresetToMonitors(preset, monitors, requireAll: true, notes);
        if (pairs.Count == 0) return Blocked(string.Join(" ", notes));

        var moves = new List<MonitorLayoutDisplay>();
        foreach (var (saved, monitor) in pairs)
        {
            if (!string.Equals(saved.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
            {
                var from = string.IsNullOrWhiteSpace(saved.DeviceName) ? "Unnamed display" : saved.DeviceName;
                notes.Add($"{from} matched {monitor.DeviceName} by number. Check that this is the intended display.");
            }
            if (saved.Width != monitor.Width || saved.Height != monitor.Height)
                notes.Add($"{monitor.DisplayLabel} will keep {monitor.Width} x {monitor.Height} (saved at {saved.Width} x {saved.Height}).");
            moves.Add(new MonitorLayoutDisplay
            {
                DeviceName = monitor.DeviceName, X = saved.X, Y = saved.Y, IsPrimary = saved.IsPrimary,
            });
        }
        return Review(monitors, moves, notes);
    }

    public static MonitorLayoutPlan ForPosition(MonitorInfo monitor, string x, string y, IReadOnlyList<MonitorInfo> monitors)
    {
        if (!int.TryParse(x, out var left) || !int.TryParse(y, out var top))
            return Blocked("Enter a whole number for both X and Y.");

        var move = new MonitorLayoutDisplay
        {
            DeviceName = monitor.DeviceName, X = left, Y = top, IsPrimary = monitor.IsPrimary,
        };
        return Review(monitors, [move], []);
    }

    public static MonitorLayoutPlan ForRestore(IReadOnlyList<MonitorLayoutDisplay> previous,
        IReadOnlyList<MonitorInfo> monitors, bool recovery)
    {
        var problem = MonitorLayoutLogic.Difference(previous, monitors, comparePositions: false);
        if (problem is not null) return Blocked(problem);
        return Review(monitors, previous, [], recovery);
    }

    private static MonitorLayoutPlan Review(IReadOnlyList<MonitorInfo> monitors, IReadOnlyList<MonitorLayoutDisplay> moves,
        List<string> notes, bool recovery = false)
    {
        var problem = MonitorLayoutLogic.DeviceProblem(monitors.Select(m => m.DeviceName));
        if (problem is not null) return Blocked(problem);
        var target = MonitorLayoutLogic.BuildTargetLayout(monitors, moves);
        var problems = MonitorLayoutLogic.Validate(target);
        if (problems.Count != 0) return Blocked(string.Join(" ", notes.Concat(problems)));

        var lines = new List<string>();
        for (var i = 0; i < monitors.Count; i++)
        {
            var current = monitors[i];
            var next = target[i];
            if (current.X == next.X && current.Y == next.Y && current.IsPrimary == next.IsPrimary) continue;
            lines.Add($"{current.DisplayLabel} ({current.DeviceName})  {current.X},{current.Y} {current.PrimaryLabel} → {next.X},{next.Y} {next.PrimaryLabel}");
        }
        var changed = lines.Count != 0;
        if (!changed)
            lines.Add(recovery ? "Reapply the current layout to replace pending settings." : "Positions and primary display already match.");
        else if (lines.Count < monitors.Count)
            lines.Add("All other displays stay in place.");
        lines.AddRange(notes);
        return new(target, string.Join(Environment.NewLine, lines), changed || recovery);
    }
}
