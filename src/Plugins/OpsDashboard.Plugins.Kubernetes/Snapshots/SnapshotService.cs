using System.Text.Json;
using k8s;
using k8s.Models;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Plugins.Kubernetes.Clusters;

namespace OpsDashboard.Plugins.Kubernetes.Snapshots;

/// <summary>
/// Reads one cluster (read-only list calls). Anything that can't be read becomes a blind spot; only an unreachable
/// cluster fails the whole snapshot.
/// </summary>
public sealed class SnapshotService(KubeClientFactory clients, SettingsService settings, ExplanationEngine explanations, TimeProvider time)
{
    public async Task<ClusterSnapshot> TakeAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        var client = await clients.GetAsync(cluster, cancellationToken);
        var chosen = settings.Plugin<KubernetesSettings>(KubernetesPlugin.PluginId).Namespaces.GetValueOrDefault(ClusterKeys.Of(cluster));
        var inScope = NamespaceScope.For(chosen);
        var blindSpots = new List<BlindSpot>();

        // Listing namespaces doubles as the connectivity check: if this fails for any reason other than
        // permissions, the cluster is unreachable and there's no point trying the rest.
        IReadOnlyList<string> allNamespaces;
        try
        {
            allNamespaces = (await client.CoreV1.ListNamespaceAsync(cancellationToken: cancellationToken)).Items
                .Select(n => n.Metadata.Name).Order().ToList();
        }
        catch (Exception ex) when (KubeErrors.IsStatus(ex, 403) && !cancellationToken.IsCancellationRequested)
        {
            allNamespaces = chosen ?? [];
            blindSpots.Add(BlindSpot(cluster, "namespaces", ex));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (KubeErrors.IsStatus(ex, 401))
                clients.Forget(cluster);
            throw new ExplainedException(KubeErrors.Explain(explanations, ex, $"Connecting to {cluster.Name}", cluster), ex);
        }

        var namespaces = allNamespaces.Where(inScope).ToList();
        var gather = new Gatherer(cluster, namespaces, inScope, blindSpots, explanations, cancellationToken);

        var nodes = gather.ClusterWide("nodes", ct => client.CoreV1.ListNodeAsync(cancellationToken: ct), l => l.Items);
        var pods = gather.Namespaced("pods",
            ct => client.CoreV1.ListPodForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: ct), l => l.Items);
        var deployments = gather.Namespaced("deployments",
            ct => client.AppsV1.ListDeploymentForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.AppsV1.ListNamespacedDeploymentAsync(ns, cancellationToken: ct), l => l.Items);
        var statefulSets = gather.Namespaced("stateful sets",
            ct => client.AppsV1.ListStatefulSetForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.AppsV1.ListNamespacedStatefulSetAsync(ns, cancellationToken: ct), l => l.Items);
        var daemonSets = gather.Namespaced("daemon sets",
            ct => client.AppsV1.ListDaemonSetForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.AppsV1.ListNamespacedDaemonSetAsync(ns, cancellationToken: ct), l => l.Items);
        var replicaSets = gather.Namespaced("replica sets",
            ct => client.AppsV1.ListReplicaSetForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.AppsV1.ListNamespacedReplicaSetAsync(ns, cancellationToken: ct), l => l.Items);
        var jobs = gather.Namespaced("jobs",
            ct => client.BatchV1.ListJobForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.BatchV1.ListNamespacedJobAsync(ns, cancellationToken: ct), l => l.Items);
        var cronJobs = gather.Namespaced("cron jobs",
            ct => client.BatchV1.ListCronJobForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.BatchV1.ListNamespacedCronJobAsync(ns, cancellationToken: ct), l => l.Items);
        var autoscalers = gather.Namespaced("autoscalers",
            ct => client.AutoscalingV2.ListHorizontalPodAutoscalerForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.AutoscalingV2.ListNamespacedHorizontalPodAutoscalerAsync(ns, cancellationToken: ct), l => l.Items);
        var events = gather.Namespaced("events",
            ct => client.CoreV1.ListEventForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.CoreV1.ListNamespacedEventAsync(ns, cancellationToken: ct), l => l.Items,
            includeClusterScoped: true);
        var ingresses = gather.Namespaced("ingresses",
            ct => client.NetworkingV1.ListIngressForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.NetworkingV1.ListNamespacedIngressAsync(ns, cancellationToken: ct), l => l.Items);
        var services = gather.Namespaced("services",
            ct => client.CoreV1.ListServiceForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.CoreV1.ListNamespacedServiceAsync(ns, cancellationToken: ct), l => l.Items);
        var endpointSlices = gather.Namespaced("endpoint slices",
            ct => client.DiscoveryV1.ListEndpointSliceForAllNamespacesAsync(cancellationToken: ct), (ns, ct) => client.DiscoveryV1.ListNamespacedEndpointSliceAsync(ns, cancellationToken: ct), l => l.Items);
        var routes = HttpRoutesAsync(client, inScope, blindSpots, cluster, cancellationToken);
        var helm = HelmRecords.ReadAsync(clients, client, namespaces, cluster, blindSpots, explanations, cancellationToken);

        await Task.WhenAll(nodes, pods, deployments, statefulSets, daemonSets, replicaSets, jobs, cronJobs, autoscalers, events,
            ingresses, services, endpointSlices, routes, helm);

        return new ClusterSnapshot(cluster, time.GetUtcNow())
        {
            AllNamespaces = allNamespaces,
            Namespaces = namespaces,
            Nodes = nodes.Result,
            Pods = pods.Result,
            Deployments = deployments.Result,
            StatefulSets = statefulSets.Result,
            DaemonSets = daemonSets.Result,
            ReplicaSets = replicaSets.Result,
            Jobs = jobs.Result,
            CronJobs = cronJobs.Result,
            Autoscalers = autoscalers.Result,
            Events = events.Result,
            Ingresses = ingresses.Result,
            Services = services.Result,
            EndpointSlices = endpointSlices.Result,
            HttpRoutes = routes.Result,
            HelmReleases = helm.Result,
            BlindSpots = blindSpots.ToList(),
        };
    }

    private BlindSpot BlindSpot(KubernetesCluster cluster, string what, Exception ex)
    {
        var why = KubeErrors.Explain(explanations, ex, $"Listing {what}", cluster);
        return new BlindSpot(cluster.Name, what, why.Summary, why);
    }

    /// <summary>Gateway API routes, if the cluster has the Gateway API installed (404 just means it doesn't).</summary>
    private async Task<IReadOnlyList<HttpRouteInfo>> HttpRoutesAsync(
        k8s.Kubernetes client, Func<string, bool> inScope, List<BlindSpot> blindSpots, KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        try
        {
            var result = await client.CustomObjects.ListClusterCustomObjectAsync("gateway.networking.k8s.io", "v1", "httproutes", cancellationToken: cancellationToken);
            var json = result is JsonElement element ? element.GetRawText() : JsonSerializer.Serialize(result);
            return GatewayRoutes.Parse(json).Where(r => inScope(r.Namespace)).ToList();
        }
        catch (Exception ex) when (KubeErrors.IsStatus(ex, 404))
        {
            return [];
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            lock (blindSpots)
                blindSpots.Add(BlindSpot(cluster, "Gateway API routes", ex));
            return [];
        }
    }

    /// <summary>Lists one kind of object, falling back to one call per namespace when cluster-wide listing is forbidden.</summary>
    private sealed class Gatherer(
        KubernetesCluster cluster, IReadOnlyList<string> namespaces, Func<string, bool> inScope, List<BlindSpot> blindSpots,
        ExplanationEngine explanations, CancellationToken cancellationToken)
    {
        public async Task<IReadOnlyList<T>> ClusterWide<TList, T>(string what, Func<CancellationToken, Task<TList>> list, Func<TList, IList<T>> items)
        {
            try
            {
                return items(await list(cancellationToken)).ToList();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Add(what, ex);
                return [];
            }
        }

        public async Task<IReadOnlyList<T>> Namespaced<TList, T>(
            string what, Func<CancellationToken, Task<TList>> all, Func<string, CancellationToken, Task<TList>> one, Func<TList, IList<T>> items,
            bool includeClusterScoped = false) where T : IKubernetesObject<V1ObjectMeta>
        {
            try
            {
                return items(await all(cancellationToken))
                    .Where(o => o.Metadata.NamespaceProperty is { } ns ? inScope(ns) : includeClusterScoped)
                    .ToList();
            }
            catch (Exception ex) when (KubeErrors.IsStatus(ex, 403) && namespaces.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                var perNamespace = await Task.WhenAll(namespaces.Select(async ns =>
                {
                    try
                    {
                        return items(await one(ns, cancellationToken)).ToList();
                    }
                    catch (Exception inner) when (!cancellationToken.IsCancellationRequested)
                    {
                        Add($"{what} in {ns}", inner);
                        return [];
                    }
                }));
                return perNamespace.SelectMany(x => x).ToList();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Add(what, ex);
                return [];
            }
        }

        private void Add(string what, Exception ex)
        {
            var why = KubeErrors.Explain(explanations, ex, $"Listing {what}", cluster);
            lock (blindSpots)
                blindSpots.Add(new BlindSpot(cluster.Name, what, why.Summary, why));
        }
    }
}
