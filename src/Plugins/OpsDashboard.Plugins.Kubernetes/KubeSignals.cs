using k8s;
using k8s.Models;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Signals;
using OpsDashboard.Plugins.Kubernetes.Clusters;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>Kubernetes limits for Signals: namespace quotas, and what pods request against what the nodes can take. Any cluster.</summary>
public sealed class KubeSignals(ClusterDirectory directory, KubeClientFactory clients, SettingsService settings, ExplanationEngine explanations) : ISignalSource
{
    public const string Quota = "k8s.quota";
    public const string Cpu = "k8s.cpu-requests";
    public const string Memory = "k8s.memory-requests";
    public const string NodePods = "k8s.node-pods";

    public string Name => "Kubernetes limits";

    public IReadOnlyList<SignalMetric> Metrics { get; } =
    [
        new(Quota, "Kubernetes namespace quota used")
        {
            Description = "Every resource with a hard limit in a namespace's ResourceQuota (CPU in cores, memory and storage in GiB, the rest as counts). Subjects are cluster/namespace/quota/resource.",
            Suggestions =
            [
                new("Namespace quota nearly used up", SignalCondition.PercentOfLimitAbove, 85)
                {
                    Description = "Over 85% of a namespace quota: new pods or rollouts will be refused with 'exceeded quota'.", Severity = Severity.Error,
                },
                new("Namespace quota will run out within 3 days", SignalCondition.ReachesLimitWithin, 3)
                {
                    Description = "At the rate use grew over the last day, a namespace quota is used up within 3 days.", WindowHours = 24,
                },
                new("Namespace pod quota nearly used up", SignalCondition.PercentOfLimitAbove, 85)
                {
                    Description = "Over 85% of a namespace's pod count quota.", Subject = "*/pods", Severity = Severity.Error,
                },
            ],
        },
        new(Cpu, "Kubernetes CPU requested", "cores")
        {
            Description = "CPU requested by pods per node pool, with the pool's allocatable CPU as the limit. Subjects are cluster/pool. Needs cluster-wide read of nodes and pods.",
            Suggestions =
            [
                new("Node pool CPU nearly all requested", SignalCondition.PercentOfLimitAbove, 85)
                {
                    Description = "Over 85% of the pool's CPU is requested: new pods won't fit unless the autoscaler can add nodes.", Severity = Severity.Error,
                },
            ],
        },
        new(Memory, "Kubernetes memory requested", "GiB")
        {
            Description = "Memory requested by pods per node pool, with the pool's allocatable memory as the limit. Subjects are cluster/pool. Needs cluster-wide read of nodes and pods.",
            Suggestions =
            [
                new("Node pool memory nearly all requested", SignalCondition.PercentOfLimitAbove, 85)
                {
                    Description = "Over 85% of the pool's memory is requested: new pods won't fit unless the autoscaler can add nodes.", Severity = Severity.Error,
                },
            ],
        },
        new(NodePods, "Pods per node", "pods")
        {
            Description = "Pods on each node, with its maximum pods as the limit. Subjects are cluster/node. Needs cluster-wide read of nodes and pods.",
            Suggestions =
            [
                new("Node nearly out of pod slots", SignalCondition.PercentOfLimitAbove, 90)
                {
                    Description = "Over 90% of a node's maximum pods: pods can't be scheduled there even with CPU and memory free.",
                },
            ],
        },
    ];

    public async Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var clusters = await directory.ListAsync(environments, cancellationToken);
        var results = await Task.WhenAll(clusters.Clusters.Select(c => ReadAsync(c, cancellationToken)));
        return new ProviderResult<IReadOnlyList<SignalSample>>(results.SelectMany(r => r.Samples).ToList(), [.. clusters.BlindSpots, .. results.SelectMany(r => r.BlindSpots)]);
    }

    private async Task<(IReadOnlyList<SignalSample> Samples, IReadOnlyList<BlindSpot> BlindSpots)> ReadAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        var blindSpots = new List<BlindSpot>();
        // You chose monitoring for it, which doesn't record quotas or what nodes can take: nothing to measure, and nothing went wrong.
        if (settings.Plugin<KubernetesSettings>(KubernetesPlugin.PluginId).Sources.GetValueOrDefault(ClusterKeys.Of(cluster)) == ClusterSource.Monitoring)
            return ([], []);
        k8s.Kubernetes client;
        try
        {
            client = await clients.GetAsync(cluster, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return ([], [Blind("every limit", ex)]);
        }

        var quotas = QuotasAsync();
        var capacity = CapacityAsync();
        return (Samples(cluster, await quotas, await capacity), blindSpots);

        async Task<IReadOnlyList<QuotaUse>> QuotasAsync()
        {
            var chosen = settings.Plugin<KubernetesSettings>(KubernetesPlugin.PluginId).Namespaces.GetValueOrDefault(ClusterKeys.Of(cluster));
            var inScope = NamespaceScope.For(chosen);
            try
            {
                try
                {
                    return KubeLimits.Quotas((await client.CoreV1.ListResourceQuotaForAllNamespacesAsync(cancellationToken: cancellationToken)).Items
                        .Where(q => inScope(q.Metadata.NamespaceProperty)));
                }
                catch (Exception ex) when (KubeErrors.IsStatus(ex, 403) && !cancellationToken.IsCancellationRequested)
                {
                    // Access to some namespaces only: ask for each of those.
                    IReadOnlyList<string> namespaces = chosen is { Count: > 0 } ? chosen
                        : (await client.CoreV1.ListNamespaceAsync(cancellationToken: cancellationToken)).Items.Select(n => n.Metadata.Name).Where(inScope).ToList();
                    var lists = await Task.WhenAll(namespaces.Select(async ns =>
                    {
                        try
                        {
                            return (await client.CoreV1.ListNamespacedResourceQuotaAsync(ns, cancellationToken: cancellationToken)).Items;
                        }
                        catch (Exception inner) when (!cancellationToken.IsCancellationRequested)
                        {
                            Add($"resource quotas in {ns}", inner);
                            return [];
                        }
                    }));
                    return KubeLimits.Quotas(lists.SelectMany(l => l));
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Add("resource quotas", ex);
                return [];
            }
        }

        async Task<IReadOnlyList<NodeAllocation>> CapacityAsync()
        {
            try
            {
                // Every namespace, watched or not: system pods take up room on the nodes too.
                var nodes = client.CoreV1.ListNodeAsync(cancellationToken: cancellationToken);
                var pods = client.CoreV1.ListPodForAllNamespacesAsync(fieldSelector: "status.phase!=Succeeded,status.phase!=Failed", cancellationToken: cancellationToken);
                await Task.WhenAll(nodes, pods);
                return KubeLimits.Allocation((await nodes).Items, (await pods).Items);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Add("node capacity (nodes and pods across the cluster)", ex);
                return [];
            }
        }

        void Add(string what, Exception ex)
        {
            lock (blindSpots)
                blindSpots.Add(Blind(what, ex));
        }

        BlindSpot Blind(string what, Exception ex)
        {
            var why = KubeErrors.Explain(explanations, ex, $"Reading {what}", cluster);
            return new BlindSpot(Name, $"{what} in {cluster.Name}{(cluster.EnvironmentName is { } env ? $" ({env})" : "")}", why.Summary, why);
        }
    }

    public static IReadOnlyList<SignalSample> Samples(KubernetesCluster cluster, IReadOnlyList<QuotaUse> quotas, IReadOnlyList<NodeAllocation> nodes)
    {
        var samples = quotas.Select(q => Sample(Quota, $"{q.Namespace}/{q.Quota}/{q.Resource}", q.Used, q.Hard)).ToList();
        foreach (var pool in nodes.GroupBy(n => n.Pool.Length > 0 ? n.Pool : "nodes"))
        {
            samples.Add(Sample(Cpu, pool.Key, Math.Round(pool.Sum(n => n.CpuRequested), 2), Math.Round(pool.Sum(n => n.CpuAllocatable), 2)));
            samples.Add(Sample(Memory, pool.Key, Math.Round(pool.Sum(n => n.MemoryRequestedGiB), 2), Math.Round(pool.Sum(n => n.MemoryAllocatableGiB), 2)));
        }
        samples.AddRange(nodes.Select(n => Sample(NodePods, n.Node, n.Pods, n.MaxPods)));
        return samples;

        SignalSample Sample(string metric, string subject, double value, double limit) => new(metric, $"{cluster.Name}/{subject}", value)
        {
            EnvironmentName = cluster.EnvironmentName,
            Provider = cluster.Provider,
            ResourceId = cluster.Id,
            Limit = limit > 0 ? limit : null,
            Href = "kubernetes",
        };
    }
}
