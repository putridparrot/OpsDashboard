using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

public sealed class AzureResourceInventory(ResourceGraphClient graph, AzureScopeDiscovery discovery) : IResourceInventoryProvider
{
    public string Provider => ProviderNames.Azure;

    public string SourceName => ResourceGraph.SourceName;

    public string DescribeCommand(IReadOnlyList<CloudScope> scopes, ResourceQuery query) => ResourceGraph.Command(scopes, query);

    public string? ShowCommand(CloudResource resource) => $"az resource show --ids {resource.Id} -o jsonc";

    public async Task<ProviderResult<IReadOnlyList<CloudResource>>> ListResourcesAsync(
        IReadOnlyList<CloudScope> scopes, ResourceQuery query, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        if (reachable.Count == 0)
            return new ProviderResult<IReadOnlyList<CloudResource>>([], blindSpots);

        var (pages, _, truncated) = await graph.QueryAsync(
            ResourceGraph.BuildQuery(reachable, query), ResourceGraph.SubscriptionIds(reachable), query.MaxResults, cancellationToken);

        var resources = pages.SelectMany(ResourceGraph.ParseRows).ToList();
        return new ProviderResult<IReadOnlyList<CloudResource>>(resources, blindSpots) { Truncated = truncated };
    }
}

internal static class AzureAccess
{
    /// <summary>
    /// Drops scopes in subscriptions the sign-in can't see, listing them as blind spots. Throws if none are left,
    /// so the page keeps its last result.
    /// </summary>
    public static async Task<(IReadOnlyList<CloudScope> Reachable, List<BlindSpot> BlindSpots)> ReachableAsync(
        AzureScopeDiscovery discovery, IReadOnlyList<CloudScope> scopes, string source, CancellationToken cancellationToken)
    {
        var requested = ResourceGraph.SubscriptionIds(scopes);
        var visible = await discovery.ListScopesAsync(null, cancellationToken);
        var missing = ResourceGraph.Inaccessible(requested, visible.Select(s => s.Id));

        var blindSpots = missing.Select(id => new BlindSpot(source, $"subscription {id}",
                "Not visible to your Azure sign-in, so it isn't included.", AzureRules.SubscriptionNotVisible(id)))
            .ToList();

        var reachable = scopes.Where(s => AzureScopes.SubscriptionIdOf(s) is { } id && !missing.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList();
        if (reachable.Count == 0 && requested.Count > 0)
            throw new ExplainedException(AzureRules.SubscriptionNotVisible(string.Join(", ", requested)));
        return (reachable, blindSpots);
    }
}
