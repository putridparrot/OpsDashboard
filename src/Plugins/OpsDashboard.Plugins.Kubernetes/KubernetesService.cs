using System.Collections.Concurrent;
using k8s.Models;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Plugins.Kubernetes.Analysis;
using OpsDashboard.Plugins.Kubernetes.Clusters;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>One cluster's state: its snapshot and what was worked out from it, or why it couldn't be read.</summary>
public sealed record ClusterView(KubernetesCluster Cluster, ClusterSnapshot? Snapshot, Explanation? Error)
{
    public IReadOnlyList<KubeProblem> Problems { get; init; } = [];
    public IReadOnlyList<WorkloadRow> Workloads { get; init; } = [];
    public IReadOnlyList<RouteRow> Routes { get; init; } = [];

    /// <summary>Still being read: what's shown is the previous read, if any.</summary>
    public bool Reading { get; init; }

    public string Key => ClusterKeys.Of(Cluster);
}

public sealed record KubeOverview(IReadOnlyList<ClusterView> Clusters, IReadOnlyList<BlindSpot> BlindSpots);

/// <summary>Reads clusters and works out problems, workloads and routes; shared by the pages and the background check.</summary>
public sealed class KubernetesService(
    ClusterDirectory directory, SnapshotService snapshots, EventArchive archive, ExplanationEngine explanations,
    SettingsService settings, TimeProvider time)
{
    public Task<ClusterList> ClustersAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken, bool fresh = false) =>
        directory.ListAsync(environments, cancellationToken, fresh);

    /// <param name="progress">
    /// Called with the overview so far as each cluster finishes (clusters not yet read show <paramref name="previous"/>'s
    /// view, marked <see cref="ClusterView.Reading"/>), so one slow cluster doesn't hold up the rest.
    /// </param>
    /// <exception cref="ExplainedException">There are clusters but none could be read.</exception>
    /// <param name="maxAge">Reuse cluster reads at most this old (e.g. the background check's); see <see cref="ClusterAsync"/>.</param>
    public async Task<KubeOverview> OverviewAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken, bool fresh = false,
        KubeOverview? previous = null, Action<KubeOverview>? progress = null, TimeSpan? maxAge = null)
    {
        var clusters = await directory.ListAsync(environments, cancellationToken, fresh);
        var views = clusters.Clusters
            .Select(c => (previous?.Clusters.FirstOrDefault(v => v.Key == ClusterKeys.Of(c)) ?? new ClusterView(c, null, null)) with { Reading = true })
            .ToArray();
        var gate = new Lock();
        KubeOverview Current()
        {
            lock (gate)
                return Overview(clusters.BlindSpots, [.. views]);
        }

        progress?.Invoke(Current());
        await Task.WhenAll(clusters.Clusters.Select(async (c, i) =>
        {
            var view = await ClusterAsync(c, cancellationToken, maxAge);
            lock (gate)
                views[i] = view;
            progress?.Invoke(Current());
        }));

        if (views.Length > 0 && views.All(v => v.Error is not null))
        {
            var first = views[0].Error!;
            throw new ExplainedException(first with { Summary = $"No cluster could be read: {first.Summary}" });
        }
        return Current();
    }

    private static KubeOverview Overview(IReadOnlyList<BlindSpot> listing, IReadOnlyList<ClusterView> views) =>
        new(views, listing.Concat(views.SelectMany(v => v.Snapshot?.BlindSpots ?? [])).ToList());

    public Task<IReadOnlyList<string>> NamespacesAsync(KubernetesCluster cluster, CancellationToken cancellationToken) =>
        snapshots.NamespacesAsync(cluster, cancellationToken);

    public IReadOnlySet<string> NoAccess(KubernetesCluster cluster) => snapshots.NoAccess(cluster);

    /// <summary>Just the pods in the watched namespaces (falling back to one call per namespace), for live logs.</summary>
    public Task<(IReadOnlyList<V1Pod> Pods, IReadOnlyList<BlindSpot> BlindSpots)> PodsAsync(KubernetesCluster cluster, CancellationToken cancellationToken) =>
        snapshots.PodsAsync(cluster, cancellationToken);

    // One read per cluster, shared: the page and the background check never read the same cluster twice at once, and
    // each can reuse what the other read moments ago. Reading a cluster takes seconds of API calls, so this matters.
    // Keyed by the namespaces watched too: a read made under another choice is never reused.
    private readonly ConcurrentDictionary<string, (ClusterView View, DateTimeOffset At)> _recent = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<ClusterView>>> _reading = new();

    /// <summary>The latest read of each cluster (by the page or the background check), for the Overview.</summary>
    public IReadOnlyList<(ClusterView View, DateTimeOffset At)> LatestViews() =>
        _recent.Values.GroupBy(r => r.View.Key).Select(g => g.MaxBy(r => r.At)).OrderBy(r => r.View.Cluster.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <param name="maxAge">Reuse a read at most this old instead of reading again; null always reads (or joins a read already under way).</param>
    public async Task<ClusterView> ClusterAsync(KubernetesCluster cluster, CancellationToken cancellationToken, TimeSpan? maxAge = null)
    {
        var key = $"{ClusterKeys.Of(cluster)}|{WatchedNamespaces.Signature(settings, cluster)}";
        if (maxAge is { } age && _recent.TryGetValue(key, out var recent) && time.GetUtcNow() - recent.At <= age)
            return recent.View with { Cluster = cluster };

        // Not cancelled with the caller: if one leaves, whoever else is waiting (or asks next) still gets the read.
        var lazy = _reading.GetOrAdd(key, _ => new Lazy<Task<ClusterView>>(() => Task.Run(() => ReadAsync(cluster, key))));
        try
        {
            return (await lazy.Value.WaitAsync(cancellationToken)) with { Cluster = cluster };
        }
        finally
        {
            if (lazy.Value.IsCompleted)
                _reading.TryRemove(new KeyValuePair<string, Lazy<Task<ClusterView>>>(key, lazy));
        }
    }

    private async Task<ClusterView> ReadAsync(KubernetesCluster cluster, string key)
    {
        var view = await ReadOnceAsync(cluster, CancellationToken.None);
        _recent[key] = (view, time.GetUtcNow());
        return view;
    }

    private async Task<ClusterView> ReadOnceAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        ClusterSnapshot snapshot;
        try
        {
            snapshot = await snapshots.TakeAsync(cluster, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new ClusterView(cluster, null, KubeErrors.Explain(explanations, ex, $"Reading {cluster.Name}", cluster));
        }

        archive.Save(ClusterKeys.Of(cluster), snapshot.Events);
        var problems = KubeAnalyzer.Analyze(snapshot, time.GetUtcNow());
        return new ClusterView(cluster, snapshot, null)
        {
            Problems = problems,
            Workloads = Workloads.Build(snapshot, problems),
            Routes = Routes.Build(snapshot),
        };
    }

    public void PruneArchive() =>
        archive.Prune(time.GetUtcNow() - TimeSpan.FromDays(Math.Max(1, settings.Plugin<KubernetesSettings>(KubernetesPlugin.PluginId).EventRetentionDays)));
}

public static class KubeLinks
{
    public static string Workload(string clusterKey, WorkloadRef w) =>
        $"kubernetes/workload?cluster={Uri.EscapeDataString(clusterKey)}&kind={w.Kind}&ns={Uri.EscapeDataString(w.Namespace)}&name={Uri.EscapeDataString(w.Name)}";
}
