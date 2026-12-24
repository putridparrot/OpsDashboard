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

    public string Key => ClusterKeys.Of(Cluster);
}

public sealed record KubeOverview(IReadOnlyList<ClusterView> Clusters, IReadOnlyList<BlindSpot> BlindSpots);

/// <summary>Reads clusters and works out problems, workloads and routes; shared by the pages and the background check.</summary>
public sealed class KubernetesService(
    ClusterDirectory directory, SnapshotService snapshots, ClusterMonitoring monitoring, EventArchive archive, ExplanationEngine explanations,
    SettingsService settings, TimeProvider time, HelmHistory? helm = null)
{
    public Task<ClusterList> ClustersAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken, bool fresh = false) =>
        directory.ListAsync(environments, cancellationToken, fresh);

    /// <exception cref="ExplainedException">There are clusters but none could be read.</exception>
    public async Task<KubeOverview> OverviewAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken, bool fresh = false)
    {
        var clusters = await directory.ListAsync(environments, cancellationToken, fresh);
        var views = await Task.WhenAll(clusters.Clusters.Select(c => ClusterAsync(c, cancellationToken)));

        if (views.Length > 0 && views.All(v => v.Error is not null))
        {
            var first = views[0].Error!;
            throw new ExplainedException(first with { Summary = $"No cluster could be read: {first.Summary}" });
        }

        var blindSpots = clusters.BlindSpots.Concat(views.SelectMany(v => v.Snapshot?.BlindSpots ?? [])).ToList();
        return new KubeOverview(views, blindSpots);
    }

    public async Task<ClusterView> ClusterAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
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
        helm?.Record(ClusterKeys.Of(cluster), snapshot.HelmReleases);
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
            problem = live.BlindSpots.Select(b => b.Explanation).FirstOrDefault(e => e is not null)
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
        s.BlindSpots.Count > 0 && s.Pods.Count == 0 && s.Nodes.Count == 0 && s.Deployments.Count == 0 && s.Events.Count == 0;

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
