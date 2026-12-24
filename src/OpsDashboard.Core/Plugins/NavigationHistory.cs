namespace OpsDashboard.Core.Plugins;

/// <summary>
/// The app's own back/forward list of page addresses. Every navigation adds a step, even one that leads to the page
/// before, except those <see cref="Back"/> and <see cref="Forward"/> asked for. Pure.
/// </summary>
public sealed class NavigationHistory(int limit = 100)
{
    private readonly List<string> _entries = [];
    private int _index = -1;
    private bool _going;

    /// <summary>Raised when the list or the position in it changes.</summary>
    public event Action? Changed;

    public bool CanGoBack => _index > 0;

    public bool CanGoForward => _index < _entries.Count - 1;

    /// <summary>The app arrived at <paramref name="url"/>, by any navigation, including the one <see cref="Back"/> asked for.</summary>
    /// <param name="linkClicked">A link was clicked, so this can't be the navigation Back or Forward asked for.</param>
    public void Visited(string url, bool linkClicked)
    {
        if (_index >= 0 && string.Equals(url.TrimEnd('/'), _entries[_index].TrimEnd('/'), StringComparison.Ordinal))
        {
            _going = false; // arrived, or a link to the page you're on
            return;
        }
        if (_going && !linkClicked)
            return; // quick clicks: a page on the way to the last one asked for

        _going = false;
        _entries.RemoveRange(_index + 1, _entries.Count - _index - 1); // a new step drops the forward ones
        _entries.Add(url);
        if (_entries.Count > limit)
            _entries.RemoveAt(0);
        _index = _entries.Count - 1;
        Changed?.Invoke();
    }

    /// <summary>Moves back a step and returns the address to go to; null when there's nowhere to go.</summary>
    public string? Back() => Move(-1);

    /// <summary>Moves forward a step and returns the address to go to; null when there's nowhere to go.</summary>
    public string? Forward() => Move(+1);

    private string? Move(int by)
    {
        var target = _index + by;
        if (target < 0 || target >= _entries.Count)
            return null;
        (_index, _going) = (target, true);
        Changed?.Invoke();
        return _entries[target];
    }
}
