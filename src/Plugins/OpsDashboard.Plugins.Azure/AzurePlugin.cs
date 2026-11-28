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

    public string Description => "Signs in with your Azure CLI login; reads subscriptions, resources, AKS clusters, Service Health and Resource Health, and runs KQL (Resource Graph, Log Analytics). Read-only.";

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new("Azure status", "azure/status", "HeartPulse", 40),
        new("Azure alerts", "azure/alerts", "AlertUrgent", 41),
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
