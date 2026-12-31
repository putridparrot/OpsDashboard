using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;
using OpsDashboard.Plugins.Kubernetes.Clusters;
using OpsDashboard.Plugins.Kubernetes.Logs;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>
/// Kubernetes, read directly from each cluster's API with your own identity (no kubectl needed). Clusters come
/// from cloud plugins (AKS…) and from kubeconfig contexts you add to an environment. When a cluster's API can't be used, what its
/// cloud's monitoring collected stands in.
/// </summary>
public sealed class KubernetesPlugin : IOpsPlugin
{
    public const string PluginId = "kubernetes";

    public string Id => PluginId;

    public string Name => "Kubernetes";

    public string Description => "What's wrong in your clusters, workloads, routes, Helm releases, events and live logs. Read-only.";

    public string Group => PluginGroups.Platform;

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new("Kubernetes", "kubernetes", "Cube", 60),
        new("Live logs", "kubernetes/logs", "TextBulletListLtr", 61),
    ];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<KubeconfigSource>();
        services.AddSingleton<IScopeDiscovery>(sp => sp.GetRequiredService<KubeconfigSource>());
        services.AddSingleton<ISignInProvider>(sp => sp.GetRequiredService<KubeconfigSource>());
        services.AddSingleton<IKubernetesClusterProvider>(sp => sp.GetRequiredService<KubeconfigSource>());

        services.AddSingleton<KubeClientFactory>();
        services.AddSingleton<ClusterDirectory>();
        services.AddSingleton<SnapshotService>();
        services.AddSingleton<ClusterMonitoring>();
        services.AddSingleton<EventArchive>();
        services.AddSingleton<KubernetesService>();
        services.AddSingleton<IMonitorTask, KubernetesCheck>();
        services.AddSingleton<Core.Investigation.IInvestigationContributor, KubeInvestigationContributor>();
        services.AddSingleton<Core.Signals.ISignalSource, KubeSignals>();
        services.AddSingleton<IChangeFeed, KubernetesChangeFeed>();
        services.AddSingleton<IOverviewCards, Cards.KubernetesCards>();
        services.AddTransient<LogStreamer>();
        services.AddSingleton<IResourceLinkProvider, KubernetesResourceLinks>();

        foreach (var rule in KubeErrors.Rules)
            services.AddSingleton<IExplanationRule>(rule);
    }
}
