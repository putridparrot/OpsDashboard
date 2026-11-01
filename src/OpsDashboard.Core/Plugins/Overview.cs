using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Plugins;

/// <summary>
/// Something attached to the Overview: a card rendered by <see cref="Component"/> (a Blazor component type from the
/// contributing plugin) with <see cref="Parameters"/>. <see cref="Severity"/>, when set, colours the card's border.
/// </summary>
public sealed record OverviewItem(string Key, string Title, Type Component, IReadOnlyDictionary<string, object?> Parameters)
{
    public int Order { get; init; } = 100;
    public Severity? Severity { get; init; }
}

/// <summary>Lets a plugin attach cards to the Overview. Register implementations as singletons.</summary>
public interface IOverviewContributor
{
    IReadOnlyList<OverviewItem> Items();

    /// <summary>Raised when the items (or their state) change, so the Overview re-renders.</summary>
    event Action? Changed;
}
