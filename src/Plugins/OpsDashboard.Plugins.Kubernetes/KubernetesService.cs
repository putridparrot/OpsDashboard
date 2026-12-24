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
    ClusterDirectory directory, SnapshotService snapshots, ClusterMonitoring monitoring, EventArchive archive, ExplanationEngine explanations,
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
        var key = $"{ClusterKeys.Of(cluster)}|{WatchedNamespaces.Signature(settings, cluster)}|{monitoring.Choice(cluster)}";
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
            snapshot = await ReadAsync(cluster, cancellationToken);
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

    /// <summary>
    /// The cluster's API, or its cloud's monitoring when you chose that or the API can't be used. Standing in for an API that
    /// failed is a blind spot (so findings only the API shows aren't cleared); choosing monitoring isn't, as it's deliberate.
    /// </summary>
    private async Task<ClusterSnapshot> ReadAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        if (monitoring.Prefers(cluster))
        {
            try
            {
                return await monitoring.SnapshotAsync(cluster, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ExplainedException(monitoring.Explain(ex, $"Reading {cluster.Name} from {cluster.MonitoringSource ?? "monitoring"}", cluster), ex);
            }
        }

        ClusterSnapshot? live = null;
        Explanation problem;
        try
        {
            live = await snapshots.TakeAsync(cluster, cancellationToken);
            if (!SawNothing(live) || !monitoring.CanStandIn(cluster))
                return live;
            problem = live.AllRefused ?? live.BlindSpots.Select(b => b.Explanation).FirstOrDefault(e => e is not null)
                ?? new Explanation("k8s.nothing-readable", "Nothing could be read", "The cluster's API answered, but refused every list.", []);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && monitoring.CanStandIn(cluster))
        {
            problem = KubeErrors.Explain(explanations, ex, $"Reading {cluster.Name}", cluster);
        }

        try
        {
            var snapshot = await monitoring.SnapshotAsync(cluster, cancellationToken);
            return snapshot with { Monitoring = snapshot.Monitoring! with { ApiProblem = problem }, BlindSpots = [StandingIn(cluster, snapshot.Monitoring!, problem)] };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var why = monitoring.Explain(ex, $"Reading {cluster.Name} from {cluster.MonitoringSource}", cluster);
            if (live is not null)
                return live with { BlindSpots = [.. live.BlindSpots, new BlindSpot(cluster.Name, $"{cluster.MonitoringSource}, instead of its API", why.Summary, why)] };
            throw new ExplainedException(problem with
            {
                LikelyCause = $"{problem.LikelyCause} {cluster.MonitoringSource} couldn't be used instead: {why.LikelyCause}",
                WhatToCheck = [.. problem.WhatToCheck, .. why.WhatToCheck],
            }, ex);
        }
    }

    /// <summary>The API answered but your identity may not list anything in it: as good as unreachable.</summary>
    internal static bool SawNothing(ClusterSnapshot s) =>
        s.AllRefused is not null || s.BlindSpots.Count > 0 && s.Pods.Count == 0 && s.Nodes.Count == 0 && s.Deployments.Count == 0 && s.Events.Count == 0;

    internal static BlindSpot StandingIn(KubernetesCluster cluster, MonitoredSource source, Explanation problem) => new(
        cluster.Name, $"parts of the cluster in {cluster.EnvironmentName}", $"Read from {source.Name}, as its API couldn't be used: {problem.Summary}.",
        problem with
        {
            LikelyCause = $"{problem.LikelyCause} Until that works, {source.Name} stands in. {source.Limits} Findings already raised for this environment stay open meanwhile, as they can't all be checked.",
            WhatToCheck = [.. problem.WhatToCheck, $"If the API will never work from here, set \"Read from\" to {source.Name} for this cluster on the Kubernetes page."],
        });

    public void PruneArchive() =>
        archive.Prune(time.GetUtcNow() - TimeSpan.FromDays(Math.Max(1, settings.Plugin<KubernetesSettings>(KubernetesPlugin.PluginId).EventRetentionDays)));
}

public static class KubeLinks
{
    public static string Workload(string clusterKey, WorkloadRef w) =>
        $"kubernetes/workload?cluster={Uri.EscapeDataString(clusterKey)}&kind={w.Kind}&ns={Uri.EscapeDataString(w.Namespace)}&name={Uri.EscapeDataString(w.Name)}";
}
