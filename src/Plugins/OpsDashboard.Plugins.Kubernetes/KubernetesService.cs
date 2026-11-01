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
    ClusterDirectory directory, SnapshotService snapshots, EventArchive archive, ExplanationEngine explanations,
    SettingsService settings, TimeProvider time)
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
