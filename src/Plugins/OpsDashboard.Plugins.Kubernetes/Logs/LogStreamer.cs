using System.Collections.Concurrent;
using k8s;
using k8s.Models;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Plugins.Kubernetes.Clusters;

namespace OpsDashboard.Plugins.Kubernetes.Logs;

public enum StreamState
{
    Following,
    Ended,
    Failed,
}

public sealed class LogStreamInfo(int index, KubernetesCluster cluster, string ns, string pod, string container)
{
    public int Index { get; } = index;
    public KubernetesCluster Cluster { get; } = cluster;
    public string Namespace { get; } = ns;
    public string Pod { get; } = pod;
    public string Container { get; } = container;
    public StreamState State { get; set; } = StreamState.Following;
    public Explanation? Problem { get; set; }
    public string Label => $"{Pod}/{Container}";
}

/// <param name="ApiProblem">Why its API isn't used; null when you chose monitoring for it (or it's the only way).</param>
public sealed record MonitoredFollow(KubernetesCluster Cluster, Explanation? ApiProblem, Task Loop);

/// <summary>
/// Follows the logs of every pod whose name contains some text, across clusters, as one stream (like
/// <c>kubectl logs -f</c> for many pods). Looks for new pods every few seconds, so pods from a rollout join. Clusters whose API
/// can't be used are followed through their cloud's monitoring, minutes behind.
/// </summary>
public sealed class LogStreamer(KubernetesService kubernetes, KubeClientFactory clients, ClusterMonitoring monitoring, SettingsService settings, ExplanationEngine explanations, TimeProvider time)
    : IAsyncDisposable
{
    public static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MonitoringInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MonitoringLookBack = TimeSpan.FromMinutes(15);
    private const int InitialTail = 100;
    private const int JoinTail = 200;

    private readonly ConcurrentDictionary<string, LogStreamInfo> _streams = new();
    private readonly ConcurrentDictionary<string, BlindSpot> _problems = new();
    private readonly ConcurrentDictionary<string, MonitoredFollow> _monitored = new();
    private int _lastIndex = -1;
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public LogBuffer Buffer { get; } = new(20_000);

    public bool Running => _stop is { IsCancellationRequested: false };

    public string Match { get; private set; } = "";

    public DateTimeOffset? LastDiscovery { get; private set; }

    /// <summary>Where the last discovery looked, for the "nothing matches" message.</summary>
    public IReadOnlyList<string> Searched { get; private set; } = [];

    public IReadOnlyList<LogStreamInfo> Streams => _streams.Values.OrderBy(s => s.Index).ToList();

    public IReadOnlyList<BlindSpot> Problems => _problems.Values.ToList();

    /// <summary>Clusters whose lines come from monitoring, with why and what that means.</summary>
    public IReadOnlyList<MonitoredFollow> Monitored => _monitored.Values.OrderBy(m => m.Cluster.Name).ToList();

    public async Task StartAsync(string match, IReadOnlyList<EnvironmentDefinition> environments, bool onlyNew)
    {
        await StopAsync();
        Buffer.Clear();
        _streams.Clear();
        _lastIndex = -1;
        _problems.Clear();
        _monitored.Clear();
        Searched = [];
        LastDiscovery = null;
        Match = match.Trim();
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _loop = Task.Run(() => DiscoverLoopAsync(environments, onlyNew, token));
    }

    public async Task StopAsync()
    {
        if (_stop is null)
            return;
        await _stop.CancelAsync();
        if (_loop is not null)
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.WhenAll(_monitored.Values.Select(m => m.Loop)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
        _stop = null;
        foreach (var stream in _streams.Values.Where(s => s.State == StreamState.Following))
            stream.State = StreamState.Ended;
    }

    /// <summary>What there is to follow: workloads and running pods in the watched namespaces, for suggestions and match counts.</summary>
    public async Task<LogTargets> TargetsAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var clusters = await kubernetes.ClustersAsync(environments, cancellationToken);
        var perCluster = await Task.WhenAll(clusters.Clusters.Select(async cluster =>
        {
            try
            {
                if (monitoring.Prefers(cluster))
                    return await MonitoredTargetsAsync(cluster, cancellationToken);
                var client = await clients.GetAsync(cluster, cancellationToken);
                var inScope = Scope(cluster);
                var deployments = client.AppsV1.ListDeploymentForAllNamespacesAsync(cancellationToken: cancellationToken);
                var statefulSets = client.AppsV1.ListStatefulSetForAllNamespacesAsync(cancellationToken: cancellationToken);
                var daemonSets = client.AppsV1.ListDaemonSetForAllNamespacesAsync(cancellationToken: cancellationToken);
                var pods = client.CoreV1.ListPodForAllNamespacesAsync(cancellationToken: cancellationToken);
                var workloads = (await deployments).Items.Select(d => ("deployment", d.Metadata))
                    .Concat((await statefulSets).Items.Select(s => ("stateful set", s.Metadata)))
                    .Concat((await daemonSets).Items.Select(d => ("daemon set", d.Metadata)))
                    .Where(w => inScope(w.Metadata.NamespaceProperty))
                    .Select(w => new LogWorkload(w.Item1, w.Metadata.NamespaceProperty, w.Metadata.Name))
                    .ToList();
                var running = (await pods).Items
                    .Where(p => p.Status?.Phase == "Running" && inScope(p.Metadata.NamespaceProperty))
                    .Select(p => new LogPod(p.Metadata.NamespaceProperty, p.Metadata.Name))
                    .ToList();
                return LogTargets.For(cluster.Name, workloads, running);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    return monitoring.CanStandIn(cluster) ? await MonitoredTargetsAsync(cluster, cancellationToken) : LogTargets.Empty;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    return LogTargets.Empty;
                }
            }
        }));
        return LogTargets.Combine(perCluster);
    }

    private async Task<LogTargets> MonitoredTargetsAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        var s = await monitoring.SnapshotAsync(cluster, cancellationToken);
        return LogTargets.For(cluster.Name,
            [
                .. s.Deployments.Select(d => new LogWorkload("deployment", d.Metadata.NamespaceProperty, d.Metadata.Name)),
                .. s.StatefulSets.Select(d => new LogWorkload("stateful set", d.Metadata.NamespaceProperty, d.Metadata.Name)),
                .. s.DaemonSets.Select(d => new LogWorkload("daemon set", d.Metadata.NamespaceProperty, d.Metadata.Name)),
            ],
            s.Pods.Where(p => p.Status.Phase == "Running").Select(p => new LogPod(p.Metadata.NamespaceProperty, p.Metadata.Name)).ToList());
    }

    private Func<string, bool> Scope(KubernetesCluster cluster) =>
        NamespaceScope.For(settings.Plugin<KubernetesSettings>(KubernetesPlugin.PluginId).Namespaces.GetValueOrDefault(ClusterKeys.Of(cluster)));

    private async Task DiscoverLoopAsync(IReadOnlyList<EnvironmentDefinition> environments, bool onlyNew, CancellationToken cancellationToken)
    {
        var first = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var clusters = await kubernetes.ClustersAsync(environments, cancellationToken);
                await Task.WhenAll(clusters.Clusters.Select(c => DiscoverAsync(c, first ? (onlyNew ? 0 : InitialTail) : JoinTail, onlyNew, cancellationToken)));
                Searched = clusters.Clusters.Select(c => $"{c.Name} ({NamespaceScope.Describe(settings.Plugin<KubernetesSettings>(KubernetesPlugin.PluginId).Namespaces.GetValueOrDefault(ClusterKeys.Of(c)))})").ToList();
                LastDiscovery = DateTimeOffset.UtcNow;
                first = false;
                await Task.Delay(DiscoveryInterval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task DiscoverAsync(KubernetesCluster cluster, int tail, bool onlyNew, CancellationToken cancellationToken)
    {
        // Once monitoring stands in, it does so until you stop: switching back would show lines twice.
        if (_monitored.ContainsKey(ClusterKeys.Of(cluster)))
            return;
        if (monitoring.Prefers(cluster))
        {
            FollowMonitoring(cluster, null, onlyNew, cancellationToken);
            return;
        }
        IList<V1Pod> pods;
        try
        {
            var client = await clients.GetAsync(cluster, cancellationToken);
            pods = (await client.CoreV1.ListPodForAllNamespacesAsync(cancellationToken: cancellationToken)).Items;
            _problems.TryRemove(cluster.Id, out _);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var why = KubeErrors.Explain(explanations, ex, "Listing pods", cluster);
            // Only if nothing of this cluster is being followed yet: a brief failure isn't a reason to switch.
            if (monitoring.CanStandIn(cluster) && !_streams.Values.Any(s => ClusterKeys.Of(s.Cluster) == ClusterKeys.Of(cluster)))
            {
                FollowMonitoring(cluster, why, onlyNew, cancellationToken);
                return;
            }
            _problems[cluster.Id] = new BlindSpot(cluster.Name, "pods", why.Summary, why);
            return;
        }

        var inScope = Scope(cluster);
        foreach (var pod in pods.Where(p => p.Status?.Phase == "Running" && inScope(p.Metadata.NamespaceProperty) && LogText.PodMatches(p.Metadata.Name, Match)))
        {
            foreach (var container in pod.Spec?.Containers ?? [])
            {
                var key = $"{ClusterKeys.Of(cluster)}|{pod.Metadata.NamespaceProperty}|{pod.Metadata.Name}|{container.Name}";
                if (_streams.TryGetValue(key, out var existing) && existing.State == StreamState.Following)
                    continue;

                // A stream that ended while its pod is still running (container restart, dropped connection) resumes.
                var info = existing ?? new LogStreamInfo(NextIndex(), cluster, pod.Metadata.NamespaceProperty, pod.Metadata.Name, container.Name);
                info.State = StreamState.Following;
                info.Problem = null;
                _streams[key] = info;
                _ = FollowAsync(info, existing is null ? tail : 0, cancellationToken);
            }
        }
    }

    private int NextIndex() => Interlocked.Increment(ref _lastIndex);

    private void FollowMonitoring(KubernetesCluster cluster, Explanation? apiProblem, bool onlyNew, CancellationToken cancellationToken)
    {
        var from = time.GetUtcNow() - (onlyNew ? TimeSpan.Zero : MonitoringLookBack);
        _monitored[ClusterKeys.Of(cluster)] = new MonitoredFollow(cluster, apiProblem, PollMonitoringAsync(cluster, from, cancellationToken));
    }

    /// <summary>Asks monitoring for newly arrived lines until stopped. Its streams have no end: a pod that's gone just stops adding lines.</summary>
    private async Task PollMonitoringAsync(KubernetesCluster cluster, DateTimeOffset arrivedAfter, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var key = ClusterKeys.Of(cluster);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var logs = await monitoring.NewLogsAsync(cluster, Match, arrivedAfter, cancellationToken);
                arrivedAfter = logs.Until;
                var inScope = Scope(cluster);
                foreach (var line in logs.Lines.Where(l => inScope(l.Namespace)))
                {
                    var info = _streams.GetOrAdd($"{key}|{line.Namespace}|{line.Pod}|{line.Container}", _ => new LogStreamInfo(NextIndex(), cluster, line.Namespace, line.Pod, line.Container));
                    Buffer.Add(info.Index, line.At, line.Text);
                }
                if (logs.Truncated)
                    _problems[cluster.Id] = new BlindSpot(cluster.Name, "some log lines", "More lines arrived at once than can be fetched: only the newest are shown. Use a more specific pod name.");
                else
                    _problems.TryRemove(cluster.Id, out _);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var why = monitoring.Explain(ex, $"Reading logs from {cluster.MonitoringSource ?? "monitoring"}", cluster);
                _problems[cluster.Id] = new BlindSpot(cluster.Name, "logs", why.Summary, why);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await Task.Delay(MonitoringInterval, time, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task FollowAsync(LogStreamInfo info, int tail, CancellationToken cancellationToken)
    {
        try
        {
            var client = await clients.GetAsync(info.Cluster, cancellationToken, streaming: true);
            await using var stream = await client.CoreV1.ReadNamespacedPodLogAsync(
                info.Pod, info.Namespace, container: info.Container, follow: true, tailLines: tail, timestamps: true,
                cancellationToken: cancellationToken);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                var (at, text) = LogText.Split(line);
                Buffer.Add(info.Index, at, text);
            }
            info.State = StreamState.Ended;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            info.State = StreamState.Ended;
        }
        catch (Exception ex)
        {
            info.State = StreamState.Failed;
            info.Problem = KubeErrors.Explain(explanations, ex, $"Following logs of {info.Label}", info.Cluster);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
