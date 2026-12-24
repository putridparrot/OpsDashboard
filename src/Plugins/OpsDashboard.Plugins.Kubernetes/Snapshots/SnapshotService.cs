using System.Collections.Concurrent;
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
    /// <summary>How long namespaces found unreadable are skipped before being tried again.</summary>
    internal static readonly TimeSpan RememberNoAccessFor = TimeSpan.FromMinutes(30);

    /// <summary>Per cluster: namespaces where even pods were refused, why, and when that was found.</summary>
    private readonly ConcurrentDictionary<string, (IReadOnlySet<string> Namespaces, Explanation Why, DateTimeOffset At)> _noAccess = new();

    /// <summary>Every other refused call, so it isn't asked again on each read.</summary>
    private readonly RefusalMemory _refusals = new(time);

    /// <summary>Just the cluster's namespace names (one call), for choosing what to watch before anything else is read.</summary>
    public async Task<IReadOnlyList<string>> NamespacesAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        var client = await clients.GetAsync(cluster, cancellationToken);
        return (await client.CoreV1.ListNamespaceAsync(cancellationToken: cancellationToken)).Items.Select(n => n.Metadata.Name).Order().ToList();
    }

    /// <summary>Namespaces recently found closed to you (even pods refused).</summary>
    public IReadOnlySet<string> NoAccess(KubernetesCluster cluster) =>
        _noAccess.TryGetValue(ClusterKeys.Of(cluster), out var known) && time.GetUtcNow() - known.At < RememberNoAccessFor
            ? known.Namespaces
            : new HashSet<string>();

    /// <summary>
    /// Just the pods in the watched namespaces, with the same per-namespace fallback and access memory as a full read:
    /// for live logs, which looks for new pods every few seconds.
    /// </summary>
    /// <exception cref="ExplainedException">The cluster couldn't be reached.</exception>
    public async Task<(IReadOnlyList<V1Pod> Pods, IReadOnlyList<BlindSpot> BlindSpots)> PodsAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        var client = await clients.GetAsync(cluster, cancellationToken);
        var chosen = WatchedNamespaces.For(settings, cluster);
        var blindSpots = new List<BlindSpot>();
        var read = await ReadPodsAsync(cluster, client, chosen, NamespaceScope.For(chosen), blindSpots, [], cancellationToken);
        return (read.Pods, blindSpots);
    }

    public async Task<ClusterSnapshot> TakeAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        var client = await clients.GetAsync(cluster, cancellationToken);
        var chosen = WatchedNamespaces.For(settings, cluster);
        var inScope = NamespaceScope.For(chosen);
        var blindSpots = new List<BlindSpot>();
        var notes = new List<string>();

        var (allNamespaces, namespaces, gather, pods, nodes) = await ReadPodsAsync(cluster, client, chosen, inScope, blindSpots, notes, cancellationToken, readNodes: true);
        var deployments = gather.Namespaced<V1DeploymentList, V1Deployment>("deployments", "apis/apps/v1", "deployments", l => l.Items);
        var statefulSets = gather.Namespaced<V1StatefulSetList, V1StatefulSet>("stateful sets", "apis/apps/v1", "statefulsets", l => l.Items);
        var daemonSets = gather.Namespaced<V1DaemonSetList, V1DaemonSet>("daemon sets", "apis/apps/v1", "daemonsets", l => l.Items);
        var replicaSets = gather.Namespaced<V1ReplicaSetList, V1ReplicaSet>("replica sets", "apis/apps/v1", "replicasets", l => l.Items);
        var jobs = gather.Namespaced<V1JobList, V1Job>("jobs", "apis/batch/v1", "jobs", l => l.Items);
        var cronJobs = gather.Namespaced<V1CronJobList, V1CronJob>("cron jobs", "apis/batch/v1", "cronjobs", l => l.Items);
        var autoscalers = gather.Namespaced<V2HorizontalPodAutoscalerList, V2HorizontalPodAutoscaler>("autoscalers", "apis/autoscaling/v2", "horizontalpodautoscalers", l => l.Items);
        var events = gather.Namespaced<Corev1EventList, Corev1Event>("events", "api/v1", "events", l => l.Items, includeClusterScoped: true);
        var ingresses = gather.Namespaced<V1IngressList, V1Ingress>("ingresses", "apis/networking.k8s.io/v1", "ingresses", l => l.Items);
        var services = gather.Namespaced<V1ServiceList, V1Service>("services", "api/v1", "services", l => l.Items);
        var endpointSlices = gather.Namespaced<V1EndpointSliceList, V1EndpointSlice>("endpoint slices", "apis/discovery.k8s.io/v1", "endpointslices", l => l.Items);
        var routes = HttpRoutesAsync(clients, client, inScope, gather, blindSpots, cluster, cancellationToken);
        var helm = HelmRecords.ReadAsync(clients, client, gather.Readable, cluster, blindSpots, explanations, _refusals, cancellationToken);

        await Task.WhenAll(nodes, deployments, statefulSets, daemonSets, replicaSets, jobs, cronJobs, autoscalers, events,
            ingresses, services, endpointSlices, routes, helm);

        return new ClusterSnapshot(cluster, time.GetUtcNow())
        {
            AllNamespaces = allNamespaces,
            Namespaces = namespaces,
            Nodes = nodes.Result,
            Pods = pods,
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
            Notes = notes.ToList(),
            AllRefused = namespaces.Count > 0 && gather.Readable.Count == 0 && _noAccess.TryGetValue(ClusterKeys.Of(cluster), out var refused) ? refused.Why : null,
        };
    }

    /// <summary>
    /// The namespaces in scope and their pods: the part of a read every caller needs, and the part that learns which
    /// namespaces are open to you. Nodes (if asked) are read alongside, being independent of namespace access.
    /// </summary>
    /// <exception cref="ExplainedException">The cluster couldn't be reached.</exception>
    private async Task<(IReadOnlyList<string> AllNamespaces, IReadOnlyList<string> Namespaces, Gatherer Gather, IReadOnlyList<V1Pod> Pods, Task<IReadOnlyList<V1Node>> Nodes)> ReadPodsAsync(
        KubernetesCluster cluster, k8s.Kubernetes client, IReadOnlyCollection<string>? chosen, Func<string, bool> inScope,
        List<BlindSpot> blindSpots, List<string> notes, CancellationToken cancellationToken, bool readNodes = false)
    {
        // Listing namespaces doubles as the connectivity check: if this fails for any reason other than
        // permissions, the cluster is unreachable and there's no point trying the rest.
        IReadOnlyList<string> allNamespaces;
        Exception? failure;
        try
        {
            var response = await clients.GetAsync(client, "api/v1/namespaces", cancellationToken);
            failure = response.Ok ? null : response.Error("api/v1/namespaces");
            allNamespaces = response.Ok
                ? (KubernetesJson.Deserialize<V1NamespaceList>(response.Body).Items ?? []).Select(n => n.Metadata.Name).Order().ToList()
                : [];
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            failure = ex; // couldn't reach the server at all
            allNamespaces = [];
        }

        if (failure is not null && KubeErrors.IsStatus(failure, 403))
        {
            allNamespaces = chosen?.Where(entry => !NamespaceScope.IsPattern(entry)).ToList() ?? [];
            blindSpots.Add(BlindSpot(cluster, "namespaces", failure));
        }
        else if (failure is not null)
        {
            if (KubeErrors.IsStatus(failure, 401))
            {
                clients.Forget(cluster);
                _refusals.Forget(ClusterKeys.Of(cluster));
            }
            throw new ExplainedException(KubeErrors.Explain(explanations, failure, $"Connecting to {cluster.Name}", cluster), failure);
        }

        var namespaces = allNamespaces.Where(inScope).ToList();
        var key = ClusterKeys.Of(cluster);
        var remembered = _noAccess.TryGetValue(key, out var known) && time.GetUtcNow() - known.At < RememberNoAccessFor ? known : default;
        var skipped = remembered.Namespaces ?? new HashSet<string>();
        var gather = new Gatherer(cluster, clients, client, namespaces.Where(ns => !skipped.Contains(ns)).ToList(), namespaces.Count > 0, inScope,
            blindSpots, notes, _refusals, explanations, cancellationToken);

        // Namespace-scoped access normally can't list nodes: that's a note, not a gap.
        var nodes = readNodes
            ? gather.ClusterWide<V1NodeList, V1Node>("nodes", "api/v1/nodes", l => l.Items,
                whenForbidden: "Node health isn't checked: your access doesn't include listing nodes (usual with namespace-scoped access).")
            : Task.FromResult<IReadOnlyList<V1Node>>([]);

        // Pods first, on their own. With namespace-scoped access, a namespace that refuses pods refuses everything,
        // and on AKS with Azure RBAC every refusal is a slow round trip to Azure (up to a second), so the other kinds
        // only ask the namespaces that let pods be read. Those found closed are skipped for a while after.
        var pods = await gather.Namespaced<V1PodList, V1Pod>("pods", "api/v1", "pods", l => l.Items, learnAccess: true);
        if (!gather.FellBack)
        {
            _noAccess.TryRemove(key, out _);
        }
        else if (gather.Refused is { Count: > 0 } refused)
        {
            var why = KubeErrors.Explain(explanations, refused[0].Error, "Listing pods", cluster);
            remembered = (skipped.Concat(refused.Select(r => r.Namespace)).ToHashSet(), why, remembered.Why is null ? time.GetUtcNow() : remembered.At);
            _noAccess[key] = remembered;
        }
        // Namespaces you named and can't read are gaps; ones only matched by the default or a pattern are just skipped.
        var closed = remembered.Namespaces?.Where(namespaces.Contains).ToList() ?? [];
        var named = closed.Where(ns => NamespaceScope.IsNamed(chosen, ns)).ToList();
        if (named.Count > 0)
            blindSpots.Add(new BlindSpot(cluster.Name, $"anything in {Gatherer.NamespaceList(named)}", remembered.Why!.Summary, remembered.Why));
        if (closed.Count > named.Count)
            notes.Add($"Skipped {Gatherer.NamespaceList(closed.Except(named))}: you don't have access to read them.");

        return (allNamespaces, namespaces, gather, pods, nodes);
    }

    private BlindSpot BlindSpot(KubernetesCluster cluster, string what, Exception ex)
    {
        var why = KubeErrors.Explain(explanations, ex, $"Listing {what}", cluster);
        return new BlindSpot(cluster.Name, what, why.Summary, why);
    }

    /// <summary>Gateway API routes, if the cluster has the Gateway API installed (404 just means it doesn't).</summary>
    private async Task<IReadOnlyList<HttpRouteInfo>> HttpRoutesAsync(KubeClientFactory clients, k8s.Kubernetes client, Func<string, bool> inScope,
        Gatherer gather, List<BlindSpot> blindSpots, KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        const string Api = "apis/gateway.networking.k8s.io/v1";
        const string What = "Gateway API routes";
        try
        {
            if (gather.Known(What, RefusalMemory.ClusterWide) is { } known)
            {
                if (KubeErrors.IsStatus(known, 404))
                    return []; // no Gateway API on this cluster
            }
            else
            {
                var response = await clients.GetAsync(client, $"{Api}/httproutes", cancellationToken);
                if (response.Ok)
                    return GatewayRoutes.Parse(response.Body).Where(r => inScope(r.Namespace)).ToList();
                var error = response.Error($"{Api}/httproutes");
                if (response.Status is not (403 or 404))
                {
                    lock (blindSpots)
                        blindSpots.Add(BlindSpot(cluster, What, error));
                    return [];
                }
                gather.Remember(What, RefusalMemory.ClusterWide, error); // a 404 (no Gateway API) needn't be asked again either
                if (response.Status == 404)
                    return [];
            }

            // Not allowed cluster-wide: ask each readable namespace instead, as for everything else.
            var perNamespace = await Task.WhenAll(gather.Readable.Where(ns => gather.Known(What, ns) is null).Select(ns => gather.LimitedAsync<IReadOnlyList<HttpRouteInfo>>(async () =>
            {
                var path = $"{Api}/namespaces/{Uri.EscapeDataString(ns)}/httproutes";
                var response = await clients.GetAsync(client, path, cancellationToken);
                if (response.Ok)
                    return GatewayRoutes.Parse(response.Body);
                gather.Remember(What, ns, response.Error(path));
                return [];
            })));
            return perNamespace.SelectMany(r => r).ToList();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            lock (blindSpots)
                blindSpots.Add(BlindSpot(cluster, What, ex));
            return [];
        }
    }

    /// <summary>Lists one kind of object, falling back to one call per namespace when cluster-wide listing is forbidden.</summary>
    private sealed class Gatherer(
        KubernetesCluster cluster, KubeClientFactory clients, k8s.Kubernetes client, IReadOnlyList<string> readable, bool anyInScope,
        Func<string, bool> inScope, List<BlindSpot> blindSpots, List<string> notes, RefusalMemory refusals, ExplanationEngine explanations,
        CancellationToken cancellationToken)
    {
        private readonly string _key = ClusterKeys.Of(cluster);

        /// <summary>
        /// One list call. A refusal or error comes back as the problem (created, never thrown); only failing to reach
        /// the server throws. See <see cref="KubeClientFactory.GetAsync"/> for why.
        /// </summary>
        private async Task<(TList? List, Exception? Problem)> ListAsync<TList>(string path) where TList : class
        {
            var response = await clients.GetAsync(client, path, cancellationToken);
            return response.Ok ? (KubernetesJson.Deserialize<TList>(response.Body), null) : (null, response.Error(path));
        }

        /// <summary>This call was refused recently: don't ask again (no request, no exception), just report it.</summary>
        public Exception? Known(string what, string ns) => refusals.Known(_key, what, ns);

        public void Remember(string what, string ns, Exception error) => refusals.Remember(_key, what, ns, error);

        /// <summary>The namespaces asked one by one when listing across all of them is refused.</summary>
        public IReadOnlyList<string> Readable { get; private set; } = readable;

        /// <summary>Listing across all namespaces was refused, so namespaces were asked one by one.</summary>
        public bool FellBack { get; private set; }

        /// <summary>From a <c>learnAccess</c> listing: the namespaces that refused it, now left out of <see cref="Readable"/>.</summary>
        public IReadOnlyList<(string Namespace, Exception Error)> Refused { get; private set; } = [];

        /// <summary>
        /// Per-namespace calls in flight at once, across every kind: with namespace-scoped access that's otherwise
        /// hundreds of requests (namespaces × kinds) fired together at the API server.
        /// </summary>
        private readonly SemaphoreSlim _slots = new(16); // measured on AKS with Azure RBAC: more is no faster

        /// <summary>Runs one per-namespace call within the shared limit.</summary>
        public async Task<T> LimitedAsync<T>(Func<Task<T>> call)
        {
            await _slots.WaitAsync(cancellationToken);
            try
            {
                return await call();
            }
            finally
            {
                _slots.Release();
            }
        }

        /// <param name="whenForbidden">If given, a refusal is this note rather than a blind spot.</param>
        public async Task<IReadOnlyList<T>> ClusterWide<TList, T>(string what, string path, Func<TList, IList<T>> items, string? whenForbidden = null)
            where TList : class
        {
            if (Known(what, RefusalMemory.ClusterWide) is { } known)
            {
                Refusal(what, known, whenForbidden);
                return [];
            }
            try
            {
                var (list, problem) = await ListAsync<TList>(path);
                if (list is not null)
                    return (items(list) ?? []).ToList();
                if (KubeErrors.IsStatus(problem!, 403))
                {
                    Remember(what, RefusalMemory.ClusterWide, problem!);
                    Refusal(what, problem!, whenForbidden);
                }
                else
                {
                    Add(what, problem!);
                }
                return [];
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Add(what, ex);
                return [];
            }
        }

        private void Refusal(string what, Exception ex, string? whenForbidden)
        {
            if (whenForbidden is null)
            {
                Add(what, ex);
                return;
            }
            lock (notes)
                notes.Add(whenForbidden);
        }

        public async Task<IReadOnlyList<T>> Namespaced<TList, T>(
            string what, string api, string resource, Func<TList, IList<T>> items,
            bool includeClusterScoped = false, bool learnAccess = false) where TList : class where T : IKubernetesObject<V1ObjectMeta>
        {
            if (Known(what, RefusalMemory.ClusterWide) is null)
            {
                try
                {
                    var (list, problem) = await ListAsync<TList>($"{api}/{resource}");
                    if (list is not null)
                    {
                        return (items(list) ?? [])
                            .Where(o => o.Metadata.NamespaceProperty is { } ns ? inScope(ns) : includeClusterScoped)
                            .ToList();
                    }
                    if (!KubeErrors.IsStatus(problem!, 403))
                    {
                        Add(what, problem!);
                        return [];
                    }
                    Remember(what, RefusalMemory.ClusterWide, problem!);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    Add(what, ex);
                    return [];
                }
            }
            if (!anyInScope)
            {
                Add(what, Known(what, RefusalMemory.ClusterWide)!); // no namespaces to fall back to
                return [];
            }

            // Not allowed cluster-wide: one call per namespace, skipping ones that refused recently.
            FellBack = true;
            var forbidden = new List<(string Namespace, Exception Error)>();
            var perNamespace = await Task.WhenAll(Readable.Select(async ns =>
            {
                if (Known(what, ns) is { } known)
                {
                    lock (forbidden)
                        forbidden.Add((ns, known));
                    return [];
                }
                await _slots.WaitAsync(cancellationToken);
                try
                {
                    var (list, problem) = await ListAsync<TList>($"{api}/namespaces/{Uri.EscapeDataString(ns)}/{resource}");
                    if (list is not null)
                        return (items(list) ?? []).ToList();
                    if (KubeErrors.IsStatus(problem!, 403))
                    {
                        Remember(what, ns, problem!);
                        lock (forbidden)
                            forbidden.Add((ns, problem!));
                    }
                    else
                    {
                        Add($"{what} in {ns}", problem!);
                    }
                    return [];
                }
                catch (Exception inner) when (!cancellationToken.IsCancellationRequested)
                {
                    Add($"{what} in {ns}", inner);
                    return [];
                }
                finally
                {
                    _slots.Release();
                }
            }));

            if (learnAccess)
            {
                // The caller reports these once, for every kind.
                Refused = forbidden;
                var refused = forbidden.Select(f => f.Namespace).ToHashSet();
                Readable = Readable.Where(ns => !refused.Contains(ns)).ToList();
            }
            else if (forbidden.Count > 0)
            {
                // Namespace-scoped access is common: one blind spot per kind, not one per namespace.
                Add($"{what} in {NamespaceList(forbidden.Select(f => f.Namespace))}", forbidden[0].Error);
            }
            return perNamespace.SelectMany(x => x).ToList();
        }

        internal static string NamespaceList(IEnumerable<string> namespaces)
        {
            var sorted = namespaces.Order(StringComparer.Ordinal).ToList();
            return sorted.Count == 1 ? sorted[0]
                : sorted.Count <= 3 ? $"{sorted.Count} namespaces ({string.Join(", ", sorted)})"
                : $"{sorted.Count} namespaces ({string.Join(", ", sorted.Take(3))}…)";
        }

        private void Add(string what, Exception ex)
        {
            var why = KubeErrors.Explain(explanations, ex, $"Listing {what}", cluster);
            lock (blindSpots)
                blindSpots.Add(new BlindSpot(cluster.Name, what, why.Summary, why));
        }
    }
}
