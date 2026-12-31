using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Kubernetes.Clusters;

public sealed record ClusterList(IReadOnlyList<KubernetesCluster> Clusters, IReadOnlyList<BlindSpot> BlindSpots);

/// <summary>Every cluster in the given environments, from whichever cluster providers their scopes need.</summary>
public sealed class ClusterDirectory(IEnumerable<IKubernetesClusterProvider> providers, ExplanationEngine explanations, TimeProvider time, PluginCatalog? plugins = null)
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(2);
    private readonly IReadOnlyList<IKubernetesClusterProvider> _providers = providers.ToList();
    private readonly Dictionary<string, (ClusterList List, DateTimeOffset At)> _cache = [];
    private readonly Lock _gate = new();

    public async Task<ClusterList> ListAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken, bool fresh = false)
    {
        var key = string.Join(',', environments.Select(e => $"{e.Id}:{string.Join(';', e.Scopes.Select(s => s.Id))}"));
        lock (_gate)
        {
            if (!fresh && _cache.TryGetValue(key, out var cached) && time.GetUtcNow() - cached.At < CacheFor)
                return cached.List;
        }

        // With clusters picked by name, only the providers holding a pick are asked: an environment's subscription
        // (there for its other resources) doesn't add every cluster in it.
        var calls = environments
            .SelectMany(env => env.Providers.Select(p => (Env: env, ProviderName: p)))
            .Where(x => !x.Env.PicksClusters || x.Env.ScopesFor(x.ProviderName).Any(s => ScopeKinds.IsPickedCluster(s.Kind)))
            .Select(async x =>
            {
                var provider = _providers.FirstOrDefault(p => string.Equals(p.Provider, x.ProviderName, StringComparison.OrdinalIgnoreCase));
                // Switched off on purpose, so not something the app fails to see.
                if (provider is null && plugins?.IsSwitchedOff(x.ProviderName, typeof(IKubernetesClusterProvider)) == true)
                    return (Clusters: (IReadOnlyList<KubernetesCluster>)[], BlindSpots: (IReadOnlyList<BlindSpot>)[]);
                if (provider is null)
                {
                    return (Clusters: (IReadOnlyList<KubernetesCluster>)[], BlindSpots: (IReadOnlyList<BlindSpot>)
                        [new BlindSpot("Kubernetes", $"{x.ProviderName} clusters in {x.Env.Name}", $"No enabled plugin finds {x.ProviderName} clusters.")]);
                }
                try
                {
                    var result = await provider.ListClustersAsync(x.Env.ScopesFor(x.ProviderName), cancellationToken);
                    return (Clusters: (IReadOnlyList<KubernetesCluster>)result.Value.Select(c => c with { EnvironmentName = x.Env.Name }).ToList(),
                        BlindSpots: result.BlindSpots);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    var why = explanations.Explain(ex, "Listing Kubernetes clusters", x.ProviderName);
                    return (Clusters: (IReadOnlyList<KubernetesCluster>)[],
                        BlindSpots: (IReadOnlyList<BlindSpot>)[new BlindSpot("Kubernetes", $"{x.ProviderName} clusters in {x.Env.Name}", why.Summary, why)]);
                }
            });

        var results = await Task.WhenAll(calls);

        // A cluster in several environments is listed once, naming them all.
        var clusters = results.SelectMany(r => r.Clusters)
            .GroupBy(ClusterKeys.Of)
            .Select(g => g.First() with { EnvironmentName = string.Join(", ", g.Select(c => c.EnvironmentName).Distinct()) })
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var list = new ClusterList(clusters, results.SelectMany(r => r.BlindSpots).ToList());

        lock (_gate)
            _cache[key] = (list, time.GetUtcNow());
        return list;
    }
}
