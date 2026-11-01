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
        (typeof(Queries.IQueryRunner), "Queries", "Query languages you can run and pin to the Overview"),
        (typeof(IOverviewContributor), "Overview cards", "Cards attached to the Overview"),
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
