using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Plugins;

/// <summary>Which services each plugin registered at start-up, so the Plugins page can say what each contributes.</summary>
public sealed class PluginRegistry(IReadOnlyDictionary<string, IReadOnlyList<Type>> registrations)
{
    /// <summary>The id used for what the core registers itself.</summary>
    public const string CoreId = "core";

    public IReadOnlyList<Type> ServicesOf(string pluginId) => registrations.GetValueOrDefault(pluginId) ?? [];
}

/// <param name="Count">How many of this kind; 1 for a capability.</param>
public sealed record Contribution(string Label, int Count, string Description);

public static class PluginCapabilities
{
    private static readonly (Type Service, string Label, string Description)[] Known =
    [
        (typeof(ISignInProvider), "Sign-in", "Signs in to a cloud with your existing login"),
        (typeof(IScopeDiscovery), "Scope discovery", "Lists subscriptions, accounts, projects or contexts for environments"),
        (typeof(IResourceInventoryProvider), "Resource inventory", "Lists the resources in a cloud"),
        (typeof(IKubernetesClusterProvider), "Kubernetes clusters", "Finds clusters and connects to them"),
        (typeof(IServiceHealthProvider), "Provider health", "Service issues, planned maintenance, advisories and resource health"),
        (typeof(IAlertProvider), "Alerts", "Alerts raised by the cloud's own monitoring rules"),
        (typeof(IChangeFeed), "Timeline", "Changes, deployments and other events for the Timeline"),
        (typeof(Queries.IQueryRunner), "Queries", "Query languages you can run and pin to the Overview"),
        (typeof(Services.IServiceMapProvider), "Service map", "Services, the calls between them, and their health from application telemetry"),
        (typeof(ICacheProvider), "Caches", "Redis caches, their settings and metrics"),
        (typeof(IRealtimeProvider), "Real-time services", "SignalR services, their settings and metrics, and negotiate telemetry"),
        (typeof(IDataPlaneTokens), "Data-plane sign-in", "Short-lived tokens from your login for services like Redis"),
        (typeof(IOverviewContributor), "Overview cards", "Cards attached to the Overview"),
        (typeof(IResourceLinkProvider), "Resource links", "Where to go from a resource: the cloud's portal or an app page"),
        (typeof(IMonitorTask), "Background checks", "Checks that run on a schedule and raise findings"),
        (typeof(IExplanationRule), "\"Why?\" rules", "Rules that explain errors and problems"),
    ];

    /// <summary>Turns the services a plugin registered into what it contributes, in a fixed order.</summary>
    public static IReadOnlyList<Contribution> Describe(IEnumerable<Type> services)
    {
        var counts = services.GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
        return Known
            .Where(k => counts.ContainsKey(k.Service))
            .Select(k => new Contribution(k.Label, counts[k.Service], k.Description))
            .ToList();
    }
}
