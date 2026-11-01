using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Azure Service Health (outages, maintenance, advisories) and Resource Health, read through Resource Graph.</summary>
public sealed class AzureServiceHealth(ResourceGraphClient graph, AzureScopeDiscovery discovery) : IServiceHealthProvider
{
    public string Provider => ProviderNames.Azure;

    public string SourceName => ServiceHealthGraph.SourceName;

    public async Task<ProviderResult<IReadOnlyList<HealthEvent>>> ListEventsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan history, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        var subscriptions = ResourceGraph.SubscriptionIds(reachable);
        if (subscriptions.Count == 0)
            return new ProviderResult<IReadOnlyList<HealthEvent>>([], blindSpots);

        var (pages, _, _) = await graph.QueryAsync(ServiceHealthGraph.EventsQuery(subscriptions, history), subscriptions, 1000, cancellationToken);
        return new ProviderResult<IReadOnlyList<HealthEvent>>(pages.SelectMany(ServiceHealthGraph.ParseEvents).ToList(), blindSpots);
    }

    public async Task<ProviderResult<IReadOnlyList<ResourceHealthStatus>>> ListUnhealthyResourcesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, "Azure Resource Health", cancellationToken);
        var subscriptions = ResourceGraph.SubscriptionIds(reachable);
        if (subscriptions.Count == 0)
            return new ProviderResult<IReadOnlyList<ResourceHealthStatus>>([], blindSpots);

        var (pages, _, _) = await graph.QueryAsync(ServiceHealthGraph.UnhealthyResourcesQuery(subscriptions), subscriptions, 1000, cancellationToken);
        var resources = pages.SelectMany(ServiceHealthGraph.ParseResources).Where(r => ServiceHealthGraph.InScopes(r.ResourceId, reachable)).ToList();
        return new ProviderResult<IReadOnlyList<ResourceHealthStatus>>(resources, blindSpots);
    }

    public IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes)
    {
        var subscriptions = ResourceGraph.SubscriptionIds(scopes);
        var list = string.Join(' ', subscriptions);
        return
        [
            $"az graph query -q \"{OneLine(ServiceHealthGraph.EventsQuery(subscriptions, Core.Health.ServiceHealthService.History))}\" --subscriptions {list}",
            $"az graph query -q \"{OneLine(ServiceHealthGraph.UnhealthyResourcesQuery(subscriptions))}\" --subscriptions {list}",
        ];
    }

    private static string OneLine(string kql) => kql.Replace("\n", " ").Replace("\"", "\\\"");
}
