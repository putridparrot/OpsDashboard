using Azure.ResourceManager;
using Azure.ResourceManager.Resources;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Subscriptions at the top level; resource groups and Application Insights resources (telemetry sources) beneath them.</summary>
public sealed class AzureScopeDiscovery(ArmClient arm) : IScopeDiscovery, IScopeSearch
{
    /// <summary>Resource groups, AKS clusters and Application Insights whose name contains the text, in every subscription you can see.</summary>
    public async Task<IReadOnlyList<CloudScope>> SearchScopesAsync(string text, string? kind, CancellationToken cancellationToken)
    {
        const int Max = 2000;
        _graph ??= new ResourceGraphClient(arm);
        var (pages, _, _) = await _graph.QueryAsync(SearchQuery(text, kind), [], Max, cancellationToken);
        var (_, rows) = QueryTables.FromObjectRows(pages, Max);
        return rows.Where(r => r[0] is { Length: > 0 })
            .Select(r => r[3] switch
            {
                "rg" => new CloudScope(ProviderNames.Azure, ScopeKinds.ResourceGroup, r[0]!, r[1]),
                ResourceGraph.ClusterType => AzureScopes.Cluster(r[0]!, $"{r[1]} ({r[2]})"),
                _ => AzureScopes.Telemetry(r[0]!, $"{r[1]} ({r[2]})"),
            })
            .OrderBy(s => s.Kind).ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static string SearchQuery(string text, string? kind = null)
    {
        var name = ResourceGraph.Literal(text.Trim());
        var groups = $"""
            resourcecontainers
            | where type =~ 'microsoft.resources/subscriptions/resourcegroups' and name contains {name}
            | project id, name, resourceGroup = name, type = 'rg'
            """;
        var types = kind switch
        {
            ScopeKinds.Telemetry => "'microsoft.insights/components'",
            ScopeKinds.Cluster => $"'{ResourceGraph.ClusterType}'",
            _ => $"'microsoft.insights/components', '{ResourceGraph.ClusterType}'",
        };
        var resources = $"""
            Resources
            | where type in~ ({types}) and name contains {name}
            | project id, name, resourceGroup, type = tolower(type)
            """;
        var kql = kind switch
        {
            ScopeKinds.ResourceGroup => groups,
            ScopeKinds.Telemetry or ScopeKinds.Cluster => resources,
            _ => $"{groups}\n| union ({resources})",
        };
        return kql.Replace("\r", "");
    }

    private ResourceGraphClient? _graph;

    public string Provider => ProviderNames.Azure;

    public string TopScopesName => "subscriptions";

    public string? ChildScopesName => "groups, clusters and telemetry";

    public async Task<IReadOnlyList<CloudScope>> ListScopesAsync(CloudScope? parent, CancellationToken cancellationToken)
    {
        var scopes = new List<CloudScope>();
        if (parent is null)
        {
            await foreach (var sub in arm.GetSubscriptions().GetAllAsync(cancellationToken))
                scopes.Add(AzureScopes.Subscription(sub.Data.SubscriptionId, sub.Data.DisplayName));
            return scopes.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        if (parent.Kind != ScopeKinds.Subscription)
            return scopes;

        var subscription = arm.GetSubscriptionResource(SubscriptionResource.CreateResourceIdentifier(parent.Id));
        await foreach (var group in subscription.GetResourceGroups().GetAllAsync(cancellationToken: cancellationToken))
            scopes.Add(new CloudScope(ProviderNames.Azure, ScopeKinds.ResourceGroup, group.Id.ToString(), group.Data.Name));

        _graph ??= new ResourceGraphClient(arm);
        var (pages, _, _) = await _graph.QueryAsync(ResourcesQuery, [parent.Id], 1000, cancellationToken);
        var (_, rows) = QueryTables.FromObjectRows(pages, 1000);
        foreach (var r in rows.Where(r => r[0] is { Length: > 0 }))
        {
            var label = $"{r[1]} ({r[2]})";
            scopes.Add(string.Equals(r[3], ResourceGraph.ClusterType, StringComparison.OrdinalIgnoreCase)
                ? AzureScopes.Cluster(r[0]!, label)
                : AzureScopes.Telemetry(r[0]!, label));
        }
        return scopes.OrderBy(s => s.Kind).ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The single resources an environment can pick: Application Insights (telemetry) and AKS clusters.</summary>
    internal const string ResourcesQuery =
        "Resources | where type in~ ('microsoft.insights/components', 'microsoft.containerservice/managedclusters') | project id, name, resourceGroup, type = tolower(type)";

    public CloudScope? GetParent(CloudScope scope) =>
        scope.Kind is ScopeKinds.ResourceGroup or ScopeKinds.Telemetry or ScopeKinds.Cluster && AzureScopes.SubscriptionOfResource(scope.Id) is { } subscriptionId
            ? AzureScopes.Subscription(subscriptionId)
            : null;

    public string ShowScopeCommand(CloudScope scope) => scope.Kind switch
    {
        ScopeKinds.ResourceGroup when AzureScopes.ResourceGroupNameOf(scope) is { } name =>
            $"az group show --subscription {AzureScopes.SubscriptionIdOf(scope)} --name {name}",
        ScopeKinds.Telemetry => $"az resource show --ids {scope.Id}",
        ScopeKinds.Cluster => $"az aks show --ids {scope.Id}",
        _ => $"az account show --subscription {scope.Id}",
    };
}

/// <summary>
/// How Azure scopes are stored: a subscription's id is its GUID; a resource group's id is its ARM id,
/// <c>/subscriptions/{guid}/resourceGroups/{name}</c>; a telemetry source's id is the Application Insights resource's ARM id.
/// </summary>
public static class AzureScopes
{
    public static CloudScope Subscription(string subscriptionId, string? displayName = null) =>
        new(ProviderNames.Azure, ScopeKinds.Subscription, subscriptionId, displayName);

    public static CloudScope ResourceGroup(string subscriptionId, string name) =>
        new(ProviderNames.Azure, ScopeKinds.ResourceGroup, $"/subscriptions/{subscriptionId}/resourceGroups/{name}", name);

    public static CloudScope Telemetry(string appInsightsId, string? displayName = null) =>
        new(ProviderNames.Azure, ScopeKinds.Telemetry, appInsightsId, displayName ?? appInsightsId[(appInsightsId.LastIndexOf('/') + 1)..]);

    public static CloudScope Cluster(string aksId, string? displayName = null) =>
        new(ProviderNames.Azure, ScopeKinds.Cluster, aksId, displayName ?? aksId[(aksId.LastIndexOf('/') + 1)..]);

    /// <summary>The AKS clusters chosen for the environment, if any: then only those are read.</summary>
    public static IReadOnlyList<CloudScope> Clusters(IReadOnlyList<CloudScope> scopes) =>
        scopes.Where(s => s.Kind == ScopeKinds.Cluster && s.Id.Contains("/managedclusters/", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// The subscription a subscription or resource group scope covers. Null for telemetry sources and clusters: they
    /// name one resource, not an area to search, so Resource Graph queries and Service Health leave them out.
    /// </summary>
    public static string? SubscriptionIdOf(CloudScope scope) => scope.Kind switch
    {
        ScopeKinds.Subscription => scope.Id,
        ScopeKinds.ResourceGroup => Segment(scope.Id, "subscriptions"),
        _ => null,
    };

    public static string? SubscriptionOfResource(string armId) => Segment(armId, "subscriptions");

    /// <summary>The Application Insights resources chosen as the environment's telemetry sources, if any.</summary>
    public static IReadOnlyList<CloudScope> TelemetrySources(IReadOnlyList<CloudScope> scopes) =>
        scopes.Where(s => s.Kind == ScopeKinds.Telemetry && s.Id.Contains("/microsoft.insights/components/", StringComparison.OrdinalIgnoreCase)).ToList();

    public static string? ResourceGroupNameOf(CloudScope scope) =>
        scope.Kind == ScopeKinds.ResourceGroup ? Segment(scope.Id, "resourceGroups") : null;

    private static string? Segment(string armId, string name)
    {
        var parts = armId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.FindIndex(parts, p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < parts.Length ? parts[index + 1] : null;
    }
}
