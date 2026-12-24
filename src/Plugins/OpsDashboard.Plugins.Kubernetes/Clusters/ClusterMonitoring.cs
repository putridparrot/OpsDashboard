using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes.Clusters;

/// <summary>Decides whether a cluster is read from its API or from the cloud's monitoring, and reads the latter.</summary>
public sealed class ClusterMonitoring(IEnumerable<IClusterMonitoringProvider> providers, SettingsService settings, ExplanationEngine explanations, TimeProvider time)
{
    private readonly IReadOnlyList<IClusterMonitoringProvider> _providers = providers.ToList();

    private KubernetesSettings Options => settings.Plugin<KubernetesSettings>(KubernetesPlugin.PluginId);

    public ClusterSource Choice(KubernetesCluster cluster) => Options.Sources.GetValueOrDefault(ClusterKeys.Of(cluster));

    public bool IsAvailable(KubernetesCluster cluster) => Find(cluster) is not null;

    /// <summary>Don't try the API: you chose monitoring, or your sign-in can't be used with it at all.</summary>
    public bool Prefers(KubernetesCluster cluster) => Choice(cluster) switch
    {
        ClusterSource.Monitoring => true,
        ClusterSource.Automatic => !cluster.ApiSupported && !cluster.Stopped && IsAvailable(cluster),
        _ => false,
    };

    /// <summary>When the API turns out not to work, monitoring can take over. Not for a stopped cluster: its state is old.</summary>
    public bool CanStandIn(KubernetesCluster cluster) => Choice(cluster) == ClusterSource.Automatic && !cluster.Stopped && IsAvailable(cluster);

    public async Task<ClusterSnapshot> SnapshotAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        var data = await Require(cluster).ReadAsync(cluster, cancellationToken);
        return MonitoringMapper.Map(cluster, data, NamespaceScope.For(Options.Namespaces.GetValueOrDefault(ClusterKeys.Of(cluster))), time.GetUtcNow());
    }

    public Task<IReadOnlyList<MonitoredLogLine>> LastLogsAsync(KubernetesCluster cluster, string ns, string pod, int maxLines, CancellationToken cancellationToken) =>
        Require(cluster).GetLastLogsAsync(cluster, ns, pod, maxLines, cancellationToken);

    public Task<MonitoredLogs> NewLogsAsync(KubernetesCluster cluster, string podNameContains, DateTimeOffset arrivedAfter, CancellationToken cancellationToken) =>
        Require(cluster).GetNewLogsAsync(cluster, podNameContains, arrivedAfter, cancellationToken);

    public IReadOnlyList<string> Commands(KubernetesCluster cluster) => Find(cluster)?.Commands(cluster) ?? [];

    /// <summary>Monitoring is a cloud service, so its errors are explained by the cloud's rules rather than Kubernetes'.</summary>
    public Explanation Explain(Exception ex, string operation, KubernetesCluster cluster) => explanations.Explain(ex, operation, cluster.Provider, cluster.Name);

    private IClusterMonitoringProvider? Find(KubernetesCluster cluster) =>
        cluster.MonitoringSource is null ? null : _providers.FirstOrDefault(p => p.Provider.Equals(cluster.Provider, StringComparison.OrdinalIgnoreCase));

    private IClusterMonitoringProvider Require(KubernetesCluster cluster) => Find(cluster) ?? throw new ExplainedException(new Explanation(
        "k8s.no-monitoring", "Monitoring isn't turned on",
        $"{cluster.Name} is set to be read from its cloud's monitoring, but that isn't turned on for the cluster (any more), or the cloud's plugin is off.",
        ["Turn monitoring on for the cluster (on AKS: Container Insights), or set \"Read from\" back to Automatic on the Kubernetes page."]));
}
