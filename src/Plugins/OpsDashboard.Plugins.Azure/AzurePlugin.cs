using Azure.Core;
using Azure.Identity;
using Azure.ResourceManager;
using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

public sealed class AzurePlugin : IOpsPlugin
{
    public string Id => "azure";

    public string Name => "Azure";

    public string Description => "Signs in with your Azure CLI login; reads subscriptions, resources, AKS clusters, Service Health and Resource Health, runs KQL (Resource Graph, Log Analytics), and reads cost, AI Search and Blob storage. Read-only.";

    public string Group => PluginGroups.Clouds;

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new("Azure status", "azure/status", "HeartPulse", 40) { Group = "Azure" },
        new("Azure alerts", "azure/alerts", "AlertUrgent", 41) { Group = "Azure" },
    ];

    public const string MessagingPart = "messaging";
    public const string RedisPart = "redis";

    public IReadOnlyList<PluginPart> Parts { get; } =
    [
        new("status", "Azure status", "Service issues, maintenance, advisories and resource health") { Registers = [typeof(IServiceHealthProvider)], Pages = ["azure/status"] },
        new("alerts", "Azure alerts", "What Azure Monitor's own alert rules raised") { Registers = [typeof(IAlertProvider)], Pages = ["azure/alerts"] },
        new("telemetry", "Application Insights", "Services map, issues, investigations, slowdowns and releases")
        {
            Registers = [typeof(Core.Services.IServiceMapProvider), typeof(Core.Telemetry.ITelemetryProvider)],
        },
        new("kubernetes", "AKS clusters", "Clusters in your subscriptions, and what Container Insights recorded")
        {
            Registers = [typeof(IKubernetesClusterProvider), typeof(IClusterMonitoringProvider)],
        },
        new(MessagingPart, "Message queues", "Service Bus queues and subscriptions, and the Service Bus and Event Hubs signals") { Registers = [typeof(Core.Messaging.IMessagingProvider)] },
        new("jobs", "Background jobs", "Data Factory pipelines and Logic Apps") { Registers = [typeof(Core.Pipelines.IPipelineProvider)] },
        new("expiry", "Key Vault and app registrations", "Expiry dates of secrets, certificates and credentials") { Registers = [typeof(Core.Expiry.IExpiryProvider)] },
        new(RedisPart, "Redis", "Azure Cache for Redis, and its signals") { Registers = [typeof(ICacheProvider)] },
        new("signalr", "SignalR", "Azure SignalR Service") { Registers = [typeof(IRealtimeProvider)] },
        new("search", "AI Search", "Search indexes and indexers") { Registers = [typeof(Core.Data.ISearchProvider)] },
        new("files", "Blob storage", "Files in storage accounts") { Registers = [typeof(Core.Data.IBlobProvider)] },
        new("cost", "Cost", "Daily cost from Cost Management") { Registers = [typeof(Core.Snapshots.ICostProvider)] },
        new("deployments", "App Service deployments", "Deployment history of Web Apps and Function Apps") { Registers = [typeof(Core.Releases.IDeploymentHistoryProvider)] },
        new("devops", "Azure DevOps", "Builds, commits, pull requests and work items in a release") { Registers = [typeof(Core.Releases.ICiProvider)] },
        new("changes", "Change history", "Resource, App Configuration and Key Vault changes on the Timeline") { Registers = [typeof(AzureResourceChanges), typeof(AzureConfigChanges)] },
        new("metrics", "Azure Monitor signals", "Database, storage, App Service and other metrics") { Registers = [typeof(AzureMetricSignals)] },
        new("limits", "Azure limit signals", "Quotas per region and node pools near their maximum") { Registers = [typeof(AzureLimitSignals)] },
    ];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<TokenCredential>(_ => CreateCredential());
        services.AddSingleton(sp => new ArmClient(sp.GetRequiredService<TokenCredential>()));

        services.AddSingleton<AzureSignInProvider>();
        services.AddSingleton<ISignInProvider>(sp => sp.GetRequiredService<AzureSignInProvider>());
        services.AddSingleton<AzureScopeDiscovery>();
        services.AddSingleton<IScopeDiscovery>(sp => sp.GetRequiredService<AzureScopeDiscovery>());
        services.AddSingleton<ResourceGraphClient>();
        services.AddSingleton<IResourceInventoryProvider, AzureResourceInventory>();
        services.AddSingleton<IKubernetesClusterProvider, AzureKubernetesProvider>();
        services.AddSingleton<IClusterMonitoringProvider, ContainerInsights>();
        services.AddSingleton<IServiceHealthProvider, AzureServiceHealth>();
        services.AddSingleton<IAlertProvider, AzureAlerts>();
        services.AddSingleton<IChangeFeed, AzureResourceChanges>();
        services.AddSingleton<Core.Queries.IQueryRunner, AzureQueries>();
        services.AddSingleton<AzureServiceMap>();
        services.AddSingleton<Core.Services.IServiceMapProvider>(sp => sp.GetRequiredService<AzureServiceMap>());
        services.AddSingleton<AzureMetricsReader>();
        services.AddSingleton<ICacheProvider, AzureRedis>();
        services.AddSingleton<IRealtimeProvider, AzureSignalR>();
        services.AddSingleton<IDataPlaneTokens, AzureDataPlaneTokens>();
        services.AddSingleton<IErrorKnowledge, AzureErrorKnowledge>();
        services.AddSingleton<IErrorKnowledge, LogQueryErrorKnowledge>();
        services.AddSingleton<IDependencyLookup, AzureDependencyLookup>();
        services.AddSingleton<Core.Telemetry.ITelemetryProvider, AzureTelemetry>();
        services.AddSingleton<IChangeFeed, AzureConfigChanges>();
        services.AddSingleton<ArmHttp>();
        services.AddSingleton<Core.Expiry.IExpiryProvider, AzureExpiry>();
        services.AddSingleton<Core.Messaging.IMessagingProvider, AzureMessaging>();
        services.AddSingleton<Core.Pipelines.IPipelineProvider, AzurePipelines>();
        services.AddSingleton<IErrorKnowledge, AzureHealthKnowledge>();
        services.AddSingleton<Core.Signals.ISignalSource, AzureMetricSignals>();
        services.AddSingleton<Core.Signals.ISignalSource, AzureLimitSignals>();
        services.AddSingleton<Core.Releases.IDeploymentHistoryProvider, AppServiceDeployments>();
        services.AddSingleton<Core.Releases.ICiProvider, AzureDevOps>();
        services.AddSingleton<AzureDataHttp>();
        services.AddSingleton<Core.Snapshots.ICostProvider, AzureCost>();
        services.AddSingleton<Core.Data.ISearchProvider, AzureSearch>();
        services.AddSingleton<Core.Data.IBlobProvider, AzureBlobs>();
        services.AddSingleton<IErrorKnowledge, AzureDataKnowledge>();

        foreach (var rule in AzureRules.All)
            services.AddSingleton<IExplanationRule>(rule);
    }

    /// <summary>
    /// Your own developer sign-in only: no environment-variable secrets, managed identity or stored keys.
    /// The CLIs keep their own tokens; this app never sees or stores anything but short-lived access tokens.
    /// </summary>
    private static TokenCredential CreateCredential() => new CachedTokenCredential(new ChainedTokenCredential(
        new AzureCliCredential(),
        new AzureDeveloperCliCredential(),
        new AzurePowerShellCredential()));
}
