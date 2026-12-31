namespace OpsDashboard.Core.Model;

/// <summary>A named environment (dev, test, prod…) and the cloud scopes it maps to.</summary>
public sealed class EnvironmentDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public List<CloudScope> Scopes { get; set; } = [];

    /// <summary>
    /// Kubernetes namespaces this environment cares about, in every one of its clusters: names or <c>*</c> patterns
    /// (e.g. <c>*-dev-*</c>). Empty means every namespace you can read except system ones. A choice made for one
    /// cluster on the Kubernetes page overrides this.
    /// </summary>
    public List<string> KubernetesNamespaces { get; set; } = [];

    /// <summary>Which caches (Redis…) this environment cares about, by name or pattern; empty means all in its scopes.</summary>
    public List<string> CacheNames { get; set; } = [];

    /// <summary>Which real-time services (SignalR…) this environment cares about, by name or pattern; empty means all in its scopes.</summary>
    public List<string> RealtimeNames { get; set; } = [];

    public IEnumerable<string> Providers =>
        Scopes.Select(s => s.Provider).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Clusters were picked by name (AKS clusters, kubeconfig contexts…): then only those are watched, and no
    /// provider goes looking for more in the environment's subscriptions.
    /// </summary>
    public bool PicksClusters => Scopes.Any(s => ScopeKinds.IsPickedCluster(s.Kind));

    /// <summary>
    /// Whether a setting that only these providers use is worth showing: it has a scope of theirs, or no scopes yet.
    /// </summary>
    public bool MayUse(IEnumerable<string> providers) =>
        Scopes.Count == 0 || Providers.Intersect(providers, StringComparer.OrdinalIgnoreCase).Any();

    public IReadOnlyList<CloudScope> ScopesFor(string provider) =>
        Scopes.Where(s => string.Equals(s.Provider, provider, StringComparison.OrdinalIgnoreCase)).ToList();
}
