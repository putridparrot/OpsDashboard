using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Ui;

/// <summary>Back and forward between the pages visited since the app started. Scoped, as the navigation manager is.</summary>
public sealed class HistoryService : IDisposable
{
    private readonly NavigationManager _navigation;
    private readonly NavigationHistory _history = new();

    public HistoryService(NavigationManager navigation)
    {
        _navigation = navigation;
        _history.Visited(Relative(navigation.Uri), false);
        navigation.LocationChanged += OnLocationChanged;
    }

    public event Action? Changed
    {
        add => _history.Changed += value;
        remove => _history.Changed -= value;
    }

    public bool CanGoBack => _history.CanGoBack;

    public bool CanGoForward => _history.CanGoForward;

    /// <summary>
    /// Goes up with each Back or Forward. The layout keys the page on it, so a step to the same page with another query
    /// opens the page afresh: many pages read their query only when they open.
    /// </summary>
    public int Moves { get; private set; }

    public void Back() => Go(_history.Back());

    public void Forward() => Go(_history.Forward());

    private void Go(string? url)
    {
        if (url is null)
            return;
        Moves++;
        _navigation.NavigateTo(url);
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e) => _history.Visited(Relative(e.Location), e.IsNavigationIntercepted);

    /// <summary>Relative to the app's base address ("" is the Overview), which is how pages link to each other.</summary>
    private string Relative(string uri) => _navigation.ToBaseRelativePath(uri);

    public void Dispose() => _navigation.LocationChanged -= OnLocationChanged;
}
