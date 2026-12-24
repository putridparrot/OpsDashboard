using System.Text.RegularExpressions;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Kubernetes.Analysis;
using OpsDashboard.Plugins.Kubernetes.Clusters;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>One Helm release revision as seen in a snapshot (Helm keeps only the latest few, so they're remembered here).</summary>
public sealed record HelmRevisionSeen(string Cluster, string Namespace, string Release, int Revision, string Status, DateTimeOffset Modified);

/// <summary>Helm release revisions seen in cluster snapshots, kept locally so upgrades show on the Timeline.</summary>
public sealed class HelmHistory(DocumentStore store)
{
    private const string Collection = "k8s-helm-revisions";

    public void Record(string clusterKey, IEnumerable<HelmRelease> releases)
    {
        foreach (var r in releases.Where(r => r.Modified is not null))
        {
            var key = $"{clusterKey}|{r.Namespace}|{r.Name}|{r.Revision}";
            var seen = new HelmRevisionSeen(clusterKey, r.Namespace, r.Name, r.Revision, r.Status, r.Modified!.Value);
            if (store.Get<HelmRevisionSeen>(Collection, key) != seen)
                store.Set(Collection, key, seen);
        }
    }

    public IReadOnlyList<HelmRevisionSeen> ForClusters(IEnumerable<string> clusterKeys) =>
        clusterKeys.SelectMany(k => store.WithPrefix<HelmRevisionSeen>(Collection, k + "|").Values).ToList();
}

/// <summary>
/// Kubernetes Deployment rollouts (from the local event archive) and Helm installs and upgrades, for the Timeline and
/// "What changed?". Both come from what the Kubernetes check has already read, so nothing extra is asked of the clusters.
/// </summary>
public sealed class KubeChangeSource(ClusterDirectory clusters, EventArchive archive, HelmHistory helm) : IChangeSource
{
    public string Name => "Kubernetes rollouts";

    public bool ReportsDeployments => true;

    public async Task<ProviderResult<IReadOnlyList<ChangeEvent>>> GetChangesAsync(ChangeQuery query, CancellationToken cancellationToken)
    {
        var list = await clusters.ListAsync(query.Environments, cancellationToken);
        if (list.Clusters.Count == 0)
            return new ProviderResult<IReadOnlyList<ChangeEvent>>([], []);
        var byKey = list.Clusters.ToDictionary(ClusterKeys.Of);
        var keys = byKey.Keys.ToHashSet(StringComparer.Ordinal);

        var changes = KubeChanges.Rollouts(archive.Scaling(keys, query.From, query.To), byKey)
            .Concat(KubeChanges.HelmChanges(helm.ForClusters(keys), byKey, query.From, query.To))
            .Where(c => c.At >= query.From && c.At <= query.To)
            .ToList();
        return new ProviderResult<IReadOnlyList<ChangeEvent>>(changes, list.BlindSpots);
    }
}

/// <summary>Turns scaling events and Helm revisions into changes. Pure, so it's unit tested.</summary>
public static partial class KubeChanges
{
    /// <summary>A new ReplicaSet scaled up while another of the same Deployment scaled down within this time: a rollout.</summary>
    public static readonly TimeSpan RolloutWindow = TimeSpan.FromMinutes(30);

    [GeneratedRegex(@"^Scaled (?<dir>up|down) replica set (?<rs>\S+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Scaled();

    /// <summary>
    /// Rollouts: a Deployment scaling up a ReplicaSet while scaling down a different one soon after (a new pod template
    /// replacing the old). Scaling one ReplicaSet up or down on its own (autoscaling) isn't a rollout.
    /// </summary>
    public static IReadOnlyList<ChangeEvent> Rollouts(IReadOnlyList<ArchivedEvent> events, IReadOnlyDictionary<string, KubernetesCluster> clusters)
    {
        var rollouts = new List<ChangeEvent>();
        foreach (var deployment in events.Where(e => e.Kind == "Deployment").GroupBy(e => (e.Cluster, e.Namespace, e.Name)))
        {
            var scaled = deployment
                .Select(e => (Event: e, Match: Scaled().Match(e.Message)))
                .Where(x => x.Match.Success)
                .Select(x => (At: x.Event.FirstSeen ?? x.Event.LastSeen, Up: x.Match.Groups["dir"].Value.Equals("up", StringComparison.OrdinalIgnoreCase), ReplicaSet: x.Match.Groups["rs"].Value))
                .OrderBy(x => x.At)
                .ToList();
            foreach (var up in scaled.Where(s => s.Up).GroupBy(s => s.ReplicaSet).Select(g => g.First()))
            {
                var replaced = scaled.FirstOrDefault(s => !s.Up && s.ReplicaSet != up.ReplicaSet && s.At >= up.At.AddMinutes(-1) && s.At - up.At <= RolloutWindow);
                if (replaced.ReplicaSet is null)
                    continue;
                clusters.TryGetValue(deployment.Key.Cluster, out var cluster);
                rollouts.Add(new ChangeEvent(up.At, $"{deployment.Key.Name} rolled out{(cluster is null ? "" : $" on {cluster.Name}")}", ChangeKind.Rollout, "Kubernetes rollouts")
                {
                    Detail = $"{deployment.Key.Namespace}: new ReplicaSet {up.ReplicaSet} replacing {replaced.ReplicaSet}",
                    Provider = cluster?.Provider,
                    EnvironmentName = cluster?.EnvironmentName,
                    Href = KubeLinks.Workload(deployment.Key.Cluster, new WorkloadRef("Deployment", deployment.Key.Namespace, deployment.Key.Name)),
                });
            }
        }
        return rollouts;
    }

    /// <summary>Helm installs, upgrades and rollbacks whose revision was written in the range.</summary>
    public static IReadOnlyList<ChangeEvent> HelmChanges(IReadOnlyList<HelmRevisionSeen> revisions, IReadOnlyDictionary<string, KubernetesCluster> clusters,
        DateTimeOffset from, DateTimeOffset to) =>
        revisions
            .Where(r => r.Modified >= from && r.Modified <= to)
            .Select(r =>
            {
                clusters.TryGetValue(r.Cluster, out var cluster);
                var what = r.Revision == 1 ? "installed" : $"upgraded to revision {r.Revision}";
                return new ChangeEvent(r.Modified, $"Helm {r.Release} {what}{(cluster is null ? "" : $" on {cluster.Name}")}", ChangeKind.Rollout, "Helm releases")
                {
                    Detail = $"{r.Namespace}: now {r.Status}",
                    Provider = cluster?.Provider,
                    EnvironmentName = cluster?.EnvironmentName,
                    Href = "kubernetes",
                };
            })
            .ToList();
}
