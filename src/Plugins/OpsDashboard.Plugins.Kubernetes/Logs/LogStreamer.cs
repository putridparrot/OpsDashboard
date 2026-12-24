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

    /// <summary>How old a cluster read (e.g. from the Kubernetes page or the background check) may be to reuse for suggestions.</summary>
    private static readonly TimeSpan TargetsMaxAge = TimeSpan.FromMinutes(2);

    /// <summary>
    /// What there is to follow: workloads and running pods in the watched namespaces, for suggestions and match counts.
    /// Uses the same cluster read as the Kubernetes pages (so the same namespace access), and says why when a cluster can't be read.
    /// </summary>
    public async Task<LogTargets> TargetsAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var clusters = await kubernetes.ClustersAsync(environments, cancellationToken);
        foreach (var spot in clusters.BlindSpots)
            _problems[$"targets|{spot.Source}|{spot.What}"] = spot;

        var perCluster = await Task.WhenAll(clusters.Clusters.Select(async cluster =>
        {
            var view = await kubernetes.ClusterAsync(cluster, cancellationToken, TargetsMaxAge);
            if (view.Snapshot is not { } s)
            {
                if (view.Error is { } error)
                    _problems[$"targets|{cluster.Id}"] = new BlindSpot(cluster.Name, "pods", error.Summary, error);
                return LogTargets.Empty;
            }
            _problems.TryRemove($"targets|{cluster.Id}", out _);
            foreach (var spot in s.BlindSpots.Where(b => b.What.Contains("pods", StringComparison.Ordinal) || b.What.StartsWith("anything", StringComparison.Ordinal)))
                _problems[$"targets|{cluster.Id}|{spot.What}"] = spot;

            var workloads = s.Deployments.Select(d => ("deployment", d.Metadata))
                .Concat(s.StatefulSets.Select(x => ("stateful set", x.Metadata)))
                .Concat(s.DaemonSets.Select(d => ("daemon set", d.Metadata)))
                .Select(w => new LogWorkload(w.Item1, w.Metadata.NamespaceProperty, w.Metadata.Name))
                .ToList();
            var running = s.Pods
                .Where(p => p.Status?.Phase == "Running")
                .Select(p => new LogPod(p.Metadata.NamespaceProperty, p.Metadata.Name))
                .ToList();
            return LogTargets.For(cluster.Name, workloads, running);
        }));
        return LogTargets.Combine(perCluster);
    }

    private async Task DiscoverLoopAsync(IReadOnlyList<EnvironmentDefinition> environments, bool onlyNew, CancellationToken cancellationToken)
    {
        var first = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var clusters = await kubernetes.ClustersAsync(environments, cancellationToken);
                await Task.WhenAll(clusters.Clusters.Select(c => DiscoverAsync(c, first ? (onlyNew ? 0 : InitialTail) : JoinTail, onlyNew, cancellationToken)));
                Searched = clusters.Clusters.Select(c => $"{c.Name} ({NamespaceScope.Describe(WatchedNamespaces.For(settings, c))})").ToList();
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
        // Same listing as the Kubernetes pages: across all namespaces if allowed, otherwise one call per watched
        // namespace (namespace-scoped access), skipping namespaces recently found closed.
        IReadOnlyList<V1Pod> pods;
        try
        {
            var (found, blindSpots) = await kubernetes.PodsAsync(cluster, cancellationToken);
            pods = found;
            // Every namespace refused you: as good as unreachable.
            if (found.Count == 0 && (blindSpots.Count > 0 || kubernetes.NoAccess(cluster).Count > 0) && CanSwitch(cluster))
            {
                FollowMonitoring(cluster, blindSpots.Select(b => b.Explanation).FirstOrDefault(e => e is not null)
                    ?? new Explanation("k8s.nothing-readable", "Nothing could be read", "The cluster's API answered, but refused to list pods in the watched namespaces.", []), onlyNew, cancellationToken);
                return;
            }
            foreach (var key in _problems.Keys.Where(k => k == cluster.Id || k.StartsWith(cluster.Id + "|", StringComparison.Ordinal)))
                _problems.TryRemove(key, out _);
            foreach (var spot in blindSpots)
                _problems[$"{cluster.Id}|{spot.What}"] = spot;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var why = ex is ExplainedException explained ? explained.Explanation : KubeErrors.Explain(explanations, ex, "Listing pods", cluster);
            if (CanSwitch(cluster))
            {
                FollowMonitoring(cluster, why, onlyNew, cancellationToken);
                return;
            }
            _problems[cluster.Id] = new BlindSpot(cluster.Name, "pods", why.Summary, why);
            return;
        }

        foreach (var pod in pods.Where(p => p.Status?.Phase == "Running" && LogText.PodMatches(p.Metadata.Name, Match)))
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

    /// <summary>Only if nothing of this cluster is being followed yet: a brief failure isn't a reason to switch.</summary>
    private bool CanSwitch(KubernetesCluster cluster) =>
        monitoring.CanStandIn(cluster) && !_streams.Values.Any(s => ClusterKeys.Of(s.Cluster) == ClusterKeys.Of(cluster));

    private Func<string, bool> Scope(KubernetesCluster cluster) => NamespaceScope.For(WatchedNamespaces.For(settings, cluster));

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
