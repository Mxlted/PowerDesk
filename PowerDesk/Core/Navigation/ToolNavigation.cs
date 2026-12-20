using CommunityToolkit.Mvvm.ComponentModel;

namespace PowerDesk.Core.Navigation;

/// <summary>Filtering and keyboard preview are independent of the open tool.</summary>
internal sealed class ToolNavigation
{
    private readonly List<ToolItem> _tools;
    private List<ToolItem> _results;
    private int _highlight = -1;

    public IReadOnlyList<ToolItem> Results => _results;
    public ToolItem? Highlighted => _highlight >= 0 ? _results[_highlight] : null;

    public ToolNavigation(IEnumerable<IPowerDeskModule> modules)
    {
        _tools = modules.Select(m => new ToolItem(m)).ToList();
        _results = _tools;
    }

    public ToolItem? Find(string id) => _tools.FirstOrDefault(item => item.Module.Id == id);

    public void CompleteStartup(string id, bool ready)
    {
        if (Find(id) is { } tool) tool.State = ready ? ToolState.Ready : ToolState.Failed;
    }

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

internal enum ToolState { Loading, Ready, Failed }

internal sealed partial class ToolItem(IPowerDeskModule module) : ObservableObject
{
    public IPowerDeskModule Module { get; } = module;
    public ToolState State { get; set; }
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isHighlighted;
}
