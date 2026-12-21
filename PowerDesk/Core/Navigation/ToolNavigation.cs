using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PowerDesk.Core.Navigation;

/// <summary>Filtering and keyboard preview are independent of the open tool.</summary>
internal sealed class ToolNavigation
{
    private readonly List<ToolItem> _tools;
    private List<ToolItem> _results;
    private int _highlight = -1;

    public IReadOnlyList<ToolItem> Results => _results;
    public IReadOnlyList<ToolItem> Tools => _tools;
    public ToolItem? Highlighted => _highlight >= 0 ? _results[_highlight] : null;
    public int HighlightedIndex => _highlight;

    public ToolNavigation(IEnumerable<IPowerDeskModule> modules)
    {
        _tools = modules.Select(m => new ToolItem(m)).ToList();
        _results = _tools;
    }

    public ToolItem? Find(string id) => _tools.FirstOrDefault(item => item.Module.Id == id);

    public void Select(string id)
    {
        foreach (var item in _tools)
            item.IsSelected = item.Module.Id == id;
    }

    public void Search(string query)
    {
        Highlight(-1);
        var terms = query.Split([' ', '\t', '-', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0)
        {
            _results = _tools;
            return;
        }

        // Stable ordering keeps equally relevant tools in their usual sidebar order.
        _results = _tools
            .Select(item => (Item: item, Rank: Rank(item.Module, terms)))
            .Where(match => match.Rank >= 0)
            .OrderByDescending(match => match.Rank)
            .Select(match => match.Item)
            .ToList();
        if (_results.Count > 0) Highlight(0);
    }

    public void MoveHighlight(int direction)
    {
        if (_results.Count == 0) return;
        var next = _highlight + direction;
        Highlight(next < 0 ? _results.Count - 1 : next % _results.Count);
    }

    private void Highlight(int index)
    {
        if (Highlighted is { } previous) previous.IsHighlighted = false;
        _highlight = index;
        if (Highlighted is { } current) current.IsHighlighted = true;
    }

    private static int Rank(IPowerDeskModule module, string[] terms)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (module.DisplayName.Equals(string.Concat(terms), comparison)) return int.MaxValue;
        var rank = 0;
        foreach (var term in terms)
        {
            if (module.DisplayName.StartsWith(term, comparison)) rank += 4;
            else if (module.DisplayName.Contains(term, comparison)) rank += 3;
            else if (module.SearchKeywords.Contains(term, comparison)) rank += 2;
            else if (module.Description.Contains(term, comparison)) rank++;
            else return -1;
        }
        return rank;
    }
}

internal enum ToolState { Loading, Ready, Limited, Failed }

internal sealed partial class ToolItem(IPowerDeskModule module) : ObservableObject
{
    public IPowerDeskModule Module { get; } = module;
    public ToolState State { get; private set; }
    public bool CanOpen => State is ToolState.Ready or ToolState.Limited;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    private string? _startupNote;
    public string ToolTip => StartupNote ?? Module.Description;

    public void CompleteStartup(bool ready)
    {
        if (!ready)
        {
            State = ToolState.Failed;
            StartupNote = $"{Module.DisplayName} could not start. Open the log in Settings for details.";
            return;
        }

        var warning = Module.StartupWarning;
        State = string.IsNullOrWhiteSpace(warning) ? ToolState.Ready : ToolState.Limited;
        if (State == ToolState.Limited)
        {
            StartupNote = $"At startup: {warning}";
            if (Module.StartupWarningSource is { } source) source.PropertyChanged += CheckRecovery;
        }
    }

    // Observe only a tool that started with a warning. Later, unrelated failures belong to its page.
    private void CheckRecovery(object? sender, PropertyChangedEventArgs args)
    {
        var warning = Module.StartupWarning;
        if (!string.IsNullOrWhiteSpace(warning))
        {
            StartupNote = $"At startup: {warning}";
            return;
        }
        if (Module.StartupWarningSource is { } source) source.PropertyChanged -= CheckRecovery;
        State = ToolState.Ready;
        StartupNote = null;
    }

    public void MarkSettingsProtected()
    {
        if (!CanOpen) return;
        if (Module.StartupWarningSource is { } source) source.PropertyChanged -= CheckRecovery;
        State = ToolState.Limited;
        StartupNote = "Saving is paused to protect unreadable settings. See the warning above the page.";
    }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isHighlighted;
}
