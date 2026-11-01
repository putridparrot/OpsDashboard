using k8s.Models;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes.Analysis;

/// <summary>A deployment, stateful set, daemon set, cron job, job, or a bare pod.</summary>
public sealed record WorkloadRef(string Kind, string Namespace, string Name)
{
    public override string ToString() => $"{Kind} {Namespace}/{Name}";
}

/// <summary>Follows owner references from pods up to the workload that manages them.</summary>
public sealed class Owners
{
    private readonly Dictionary<(string, string), V1ReplicaSet> _replicaSets;
    private readonly Dictionary<(string, string), V1Job> _jobs;

    public Owners(ClusterSnapshot snapshot)
    {
        _replicaSets = snapshot.ReplicaSets.ToDictionary(r => (r.Metadata.NamespaceProperty, r.Metadata.Name));
        _jobs = snapshot.Jobs.ToDictionary(j => (j.Metadata.NamespaceProperty, j.Metadata.Name));
    }

    public WorkloadRef WorkloadOf(V1Pod pod)
    {
        var ns = pod.Metadata.NamespaceProperty;
        var owner = Controller(pod.Metadata);
        return owner?.Kind switch
        {
            "ReplicaSet" when _replicaSets.TryGetValue((ns, owner.Name), out var rs) && Controller(rs.Metadata) is { Kind: "Deployment" } d =>
                new WorkloadRef("Deployment", ns, d.Name),
            "Job" when _jobs.TryGetValue((ns, owner.Name), out var job) && Controller(job.Metadata) is { Kind: "CronJob" } c =>
                new WorkloadRef("CronJob", ns, c.Name),
            "ReplicaSet" or "Job" or "StatefulSet" or "DaemonSet" => new WorkloadRef(owner.Kind, ns, owner.Name),
            _ => new WorkloadRef("Pod", ns, pod.Metadata.Name),
        };
    }

    public static V1OwnerReference? Controller(V1ObjectMeta meta) =>
        meta.OwnerReferences?.FirstOrDefault(o => o.Controller == true) ?? meta.OwnerReferences?.FirstOrDefault();

    /// <summary>The job's cron job, if it has one.</summary>
    public static string? CronJobOf(V1Job job) => Controller(job.Metadata) is { Kind: "CronJob" } c ? c.Name : null;
}
