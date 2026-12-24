using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>Background check: reads every cluster, raises its problems as findings, and archives its events.</summary>
public sealed class KubernetesCheck(KubernetesService kubernetes) : IMonitorTask
{
    public string Id => "kubernetes.problems";

    public string Name => "Kubernetes";

    public string Description => "Crash loops, OOM kills, unschedulable pods, image pulls, unready nodes, stuck rollouts, probes, autoscalers, cron jobs… in every cluster. Also keeps a local copy of cluster events.";

    // Each read is dozens of API calls per cluster; every few minutes is plenty for findings.
    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    /// <summary>A read the Kubernetes page did this recently is reused rather than repeated.</summary>
    internal static readonly TimeSpan ReuseFor = TimeSpan.FromMinutes(2);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var clusters = await kubernetes.ClustersAsync(context.Environments, cancellationToken, fresh: true);
        var views = await Task.WhenAll(clusters.Clusters.Select(c => kubernetes.ClusterAsync(c, cancellationToken, ReuseFor)));
        kubernetes.PruneArchive();

        var findings = new List<FindingReport>();
        foreach (var view in views)
        {
            var cluster = view.Cluster;
            if (view.Error is { } error)
            {
                findings.Add(new FindingReport($"{view.Key}|unreachable", Severity.Error, $"Can't read cluster {cluster.Name}",
                    $"Nothing in {cluster.Name} ({cluster.EnvironmentName}) is being checked: {error.Summary}.")
                {
                    Provider = cluster.Provider,
                    ResourceId = cluster.Id,
                    EnvironmentName = cluster.EnvironmentName,
                    Explanation = error,
                });
                continue;
            }

            findings.AddRange(view.Problems.Select(p => new FindingReport($"{view.Key}|{p.Key}", p.Severity, $"{p.Title} ({cluster.Name})", p.Detail)
            {
                Provider = cluster.Provider,
                ResourceId = p.Namespace is null ? $"{p.ObjectKind}/{p.ObjectName}" : $"{p.Namespace}/{p.ObjectKind}/{p.ObjectName}",
                EnvironmentName = cluster.EnvironmentName,
                Explanation = p.Why,
                Evidence = p.Workload is { } w ? [new EvidenceLink($"Open {w.Kind.ToLowerInvariant()} {w.Name}", KubeLinks.Workload(view.Key, w))] : [],
            }));
        }

        var blindSpots = clusters.BlindSpots.Concat(views.SelectMany(v => v.Snapshot?.BlindSpots ?? [])).ToList();
        return new MonitorResult(findings, blindSpots);
    }
}
