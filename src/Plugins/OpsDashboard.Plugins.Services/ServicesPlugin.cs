using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Plugins.Services;

/// <summary>
/// The services map: how your services call each other and what they depend on, with health from application
/// telemetry. Cloud-neutral: it draws whatever the cloud plugins' service-map providers return, merged.
/// </summary>
public sealed class ServicesPlugin : IOpsPlugin
{
    public string Id => "services";

    public string Name => "Services";

    public string Description => "A map of your services and the calls between them, with failure rates and p95 latency compared with the previous window.";

    public string Group => PluginGroups.Applications;

    public IReadOnlyList<NavItem> NavItems { get; } = [new("Services", "services", "Organization", 45)];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<Core.Providers.IResourceLinkProvider, ServiceResourceLinks>();
        services.AddSingleton<Core.Plugins.IOverviewCards, Cards.ServicesCards>();
    }
}
