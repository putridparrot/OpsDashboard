using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Azure Monitor alerts in an environment's subscriptions and resource groups, from Resource Graph. Reader is
/// enough; alerts are never acknowledged or closed, and rules never changed.
/// </summary>
public sealed class AzureAlerts(ResourceGraphClient graph, AzureScopeDiscovery discovery) : IAlertProvider
{
    public string Provider => ProviderNames.Azure;

    public string SourceName => AzureAlertRules.SourceName;

    public async Task<ProviderResult<IReadOnlyList<CloudAlert>>> ListAlertsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan history, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        var subscriptions = ResourceGraph.SubscriptionIds(reachable);
        if (subscriptions.Count == 0)
            return new ProviderResult<IReadOnlyList<CloudAlert>>([], blindSpots);

        var (pages, _, truncated) = await graph.QueryAsync(AzureAlertRules.Query(reachable, history), subscriptions, 5000, cancellationToken);
        if (truncated)
            blindSpots = [.. blindSpots, new BlindSpot(SourceName, "older alerts", "More than 5,000 alerts: only the newest are shown.")];
        return new ProviderResult<IReadOnlyList<CloudAlert>>(pages.SelectMany(AzureAlertRules.Parse).ToList(), blindSpots);
    }

    public IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes, TimeSpan history)
    {
        var kql = AzureAlertRules.Query(scopes, history).Replace("\n", " ").Replace("\"", "\\\"");
        return [$"az graph query -q \"{kql}\" --subscriptions {string.Join(' ', ResourceGraph.SubscriptionIds(scopes))}", "az monitor alert list -o table"];
    }
}
