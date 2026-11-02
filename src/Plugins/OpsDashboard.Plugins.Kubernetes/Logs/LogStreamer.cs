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

/// <summary>
/// Follows the logs of every pod whose name contains some text, across clusters, as one stream (like
/// <c>kubectl logs -f</c> for many pods). Looks for new pods every few seconds, so pods from a rollout join.
/// </summary>
public sealed class LogStreamer(KubernetesService kubernetes, KubeClientFactory clients, SettingsService settings, ExplanationEngine explanations)
    : IAsyncDisposable
{
    public static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(10);
    private const int InitialTail = 100;
    private const int JoinTail = 200;

    private readonly ConcurrentDictionary<string, LogStreamInfo> _streams = new();
    private readonly ConcurrentDictionary<string, BlindSpot> _problems = new();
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

    public async Task StartAsync(string match, IReadOnlyList<EnvironmentDefinition> environments, bool onlyNew)
    {
        await StopAsync();
        Buffer.Clear();
        _streams.Clear();
        _problems.Clear();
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
                return LogTargets.Empty;
            }
        }));
        return LogTargets.Combine(perCluster);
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
                await Task.WhenAll(clusters.Clusters.Select(c => DiscoverAsync(c, first ? (onlyNew ? 0 : InitialTail) : JoinTail, cancellationToken)));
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

    private async Task DiscoverAsync(KubernetesCluster cluster, int tail, CancellationToken cancellationToken)
    {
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
                var info = existing ?? new LogStreamInfo(_streams.Count, cluster, pod.Metadata.NamespaceProperty, pod.Metadata.Name, container.Name);
                info.State = StreamState.Following;
                info.Problem = null;
                _streams[key] = info;
                _ = FollowAsync(info, existing is null ? tail : 0, cancellationToken);
            }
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
