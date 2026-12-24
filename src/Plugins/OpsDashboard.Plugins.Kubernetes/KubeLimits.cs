using k8s.Models;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>One resource in a namespace ResourceQuota: what's used against the hard limit, in readable units.</summary>
public sealed record QuotaUse(string Namespace, string Quota, string Resource, double Used, double Hard);

/// <summary>What the pods on one node request against what it can take (allocatable).</summary>
public sealed record NodeAllocation(
    string Node, string Pool, double CpuRequested, double CpuAllocatable, double MemoryRequestedGiB, double MemoryAllocatableGiB, int Pods, int MaxPods);

/// <summary>Works out quota use and node allocation from Kubernetes objects. Pure, so it's unit tested.</summary>
public static class KubeLimits
{
    private const double GiB = 1024.0 * 1024 * 1024;

    /// <summary>The node pool label of AKS (new and old), EKS and GKE.</summary>
    private static readonly string[] PoolLabels = ["kubernetes.azure.com/agentpool", "agentpool", "eks.amazonaws.com/nodegroup", "cloud.google.com/gke-nodepool"];

    /// <summary>Every resource with a hard limit. CPU in cores, memory and storage in GiB, everything else as a count.</summary>
    public static IReadOnlyList<QuotaUse> Quotas(IEnumerable<V1ResourceQuota> quotas) =>
        (from q in quotas
         from hard in q.Status?.Hard ?? new Dictionary<string, ResourceQuantity>()
         select new QuotaUse(q.Metadata.NamespaceProperty, q.Metadata.Name, hard.Key, Readable(hard.Key, Amount(q.Status!.Used, hard.Key)), Readable(hard.Key, hard.Value.ToDouble())))
        .ToList();

    /// <summary>Per node, the CPU and memory its unfinished pods request against its allocatable capacity.</summary>
    public static IReadOnlyList<NodeAllocation> Allocation(IEnumerable<V1Node> nodes, IEnumerable<V1Pod> pods)
    {
        var onNode = pods
            .Where(p => p.Status?.Phase is not ("Succeeded" or "Failed") && !string.IsNullOrEmpty(p.Spec?.NodeName))
            .ToLookup(p => p.Spec.NodeName);
        return nodes.Select(n =>
        {
            var placed = onNode[n.Metadata.Name].ToList();
            var allocatable = n.Status?.Allocatable;
            var labels = n.Metadata.Labels ?? new Dictionary<string, string>();
            return new NodeAllocation(n.Metadata.Name,
                PoolLabels.Select(l => labels.TryGetValue(l, out var pool) ? pool : null).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "",
                Math.Round(placed.Sum(p => Requested(p, "cpu")), 3), Math.Round(Amount(allocatable, "cpu"), 3),
                Math.Round(placed.Sum(p => Requested(p, "memory")) / GiB, 3), Math.Round(Amount(allocatable, "memory") / GiB, 3),
                placed.Count, (int)Amount(allocatable, "pods"));
        }).ToList();
    }

    /// <summary>
    /// What the scheduler reserves for a pod: its containers and sidecars (init containers that keep running) added up, or
    /// the most needed while starting (one init container plus the sidecars started before it) if that's more; plus overhead.
    /// </summary>
    internal static double Requested(V1Pod pod, string resource)
    {
        double sidecars = 0, starting = 0;
        foreach (var init in pod.Spec.InitContainers ?? [])
        {
            var request = Amount(init.Resources?.Requests, resource);
            if (init.RestartPolicy == "Always")
                sidecars += request;
            else
                starting = Math.Max(starting, sidecars + request);
        }
        var running = sidecars + (pod.Spec.Containers ?? []).Sum(c => Amount(c.Resources?.Requests, resource));
        return Math.Max(running, starting) + Amount(pod.Spec.Overhead, resource);
    }

    private static double Readable(string resource, double amount) =>
        Math.Round(resource.Contains("memory", StringComparison.Ordinal) || resource.Contains("storage", StringComparison.Ordinal) && !resource.EndsWith("persistentvolumeclaims", StringComparison.Ordinal)
            ? amount / GiB : amount, 3);

    private static double Amount(IDictionary<string, ResourceQuantity>? amounts, string resource) =>
        amounts is not null && amounts.TryGetValue(resource, out var quantity) ? quantity.ToDouble() : 0;
}
