using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Gcp;

/// <summary>Google Cloud. So far only what it publishes about itself, which needs no sign-in; accounts and resources come later.</summary>
public sealed class GcpPlugin : IOpsPlugin
{
    public const string StatusCard = "gcp.status";

    public string Id => ProviderNames.Gcp;

    public string Name => "Google Cloud";

    public string Description => "Google Cloud's public status: open and recent events by region and service. Also explains Google Cloud error codes and host names. Needs no account or sign-in.";

    public string Group => PluginGroups.Clouds;

    public IReadOnlyList<NavItem> NavItems => [new("Google Cloud status", "gcp/status", "HeartPulse", 41) { Group = Name }];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<GcpStatus>();
        services.AddSingleton<IErrorKnowledge, GcpErrorKnowledge>();
        services.AddSingleton<IServiceHealthProvider>(sp => sp.GetRequiredService<GcpStatus>());
        services.AddSingleton<IOverviewCards, GcpCards>();
    }
}

public sealed class GcpCards : IOverviewCards
{
    public IReadOnlyList<CardKind> Kinds { get; } =
    [
        new(GcpPlugin.StatusCard, "Google Cloud status", "Open events on Google Cloud's public status page that affect what you follow.", typeof(GcpStatusCard))
        {
            Href = _ => "gcp/status", CheckId = "core.provider-health",
        },
    ];
}
