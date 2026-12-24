using System.Text.RegularExpressions;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Plugins.Kubernetes.Analysis;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>
/// Deployment rollouts (from the events the app keeps, so only while it was running) and Helm upgrades, in the
/// environment's clusters and watched namespaces, for the Timeline.
/// </summary>
public sealed class KubernetesChangeFeed(KubernetesService kubernetes, EventArchive archive) : IChangeFeed
{
    /// <summary>A cluster read this recently (by the page or the background check) is reused for its Helm releases.</summary>
    private static readonly TimeSpan ReuseFor = TimeSpan.FromMinutes(15);

    public string Name => "Kubernetes rollouts";

    public bool ReportsDeployments => true;

    public async Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var clusters = await kubernetes.ClustersAsync([environment], cancellationToken);
        if (clusters.Clusters.Count == 0)
            return new ProviderResult<IReadOnlyList<ChangeEvent>>([], []);

        var names = clusters.Clusters.ToDictionary(ClusterKeys.Of, c => c.Name);
        var rollouts = KubeChangeRules.Rollouts(archive.Recent(names.Keys, from, max: 20000).Where(e => e.LastSeen <= to))
            .Select(r => new ChangeEvent(r.At, ChangeKind.Deployment, $"{r.Deployment} rolled out on {names[r.Cluster]}", Name)
            {
                Detail = $"{r.Namespace}: new ReplicaSet {r.ReplicaSet}",
                Href = KubeLinks.Workload(r.Cluster, new WorkloadRef("Deployment", r.Namespace, r.Deployment)),
                ResourceId = $"{r.Namespace}/Deployment/{r.Deployment}",
            });

        var views = await Task.WhenAll(clusters.Clusters.Select(c => kubernetes.ClusterAsync(c, cancellationToken, ReuseFor)));
        var helm = views.Where(v => v.Snapshot is not null).SelectMany(v => v.Snapshot!.HelmReleases
            .Where(h => h.Modified is { } at && at >= from && at <= to)
            .Select(h => new ChangeEvent(h.Modified!.Value, ChangeKind.Deployment, $"Helm release {h.Name} at revision {h.Revision} on {v.Cluster.Name}", Name)
            {
                Detail = $"{h.Namespace}: {h.Status}",
                Severity = h.Status is "failed" ? Severity.Error : null,
                ResourceId = $"{h.Namespace}/HelmRelease/{h.Name}",
            }));

        return new ProviderResult<IReadOnlyList<ChangeEvent>>(rollouts.Concat(helm).ToList(), clusters.BlindSpots);
    }
}

public sealed record Rollout(string Cluster, string Namespace, string Deployment, string ReplicaSet, DateTimeOffset At);

/// <summary>Reading rollouts from Kubernetes events. Pure, so unit tested.</summary>
public static partial class KubeChangeRules
{
    /// <summary>
    /// A rollout is a Deployment scaling up a ReplicaSet from nothing: "Scaled up replica set web-7d9f to 3", or (newer
    /// Kubernetes) "… from 0 to 3". An autoscaler growing the same ReplicaSet ("from 2 to 4") isn't one. Each new
    /// ReplicaSet counts once, at its first scale-up.
    /// </summary>
    public static IReadOnlyList<Rollout> Rollouts(IEnumerable<ArchivedEvent> events) =>
        events
            .Where(e => e.Reason == "ScalingReplicaSet" && e.Kind == "Deployment")
            .Select(e => (Event: e, Match: ScaledUp().Match(e.Message)))
            .Where(x => x.Match.Success && (!x.Match.Groups["from"].Success || x.Match.Groups["from"].Value == "0"))
            .GroupBy(x => (x.Event.Cluster, x.Event.Namespace, x.Event.Name, ReplicaSet: x.Match.Groups["rs"].Value))
            .Select(g => new Rollout(g.Key.Cluster, g.Key.Namespace, g.Key.Name, g.Key.ReplicaSet, g.Min(x => x.Event.FirstSeen ?? x.Event.LastSeen)))
            .OrderBy(r => r.At)
            .ToList();

    [GeneratedRegex(@"^Scaled up replica set (?<rs>\S+?)(?: from (?<from>\d+))? to \d+", RegexOptions.CultureInvariant)]
    private static partial Regex ScaledUp();
}
