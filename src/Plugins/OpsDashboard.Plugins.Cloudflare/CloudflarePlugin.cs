using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Plugins.Cloudflare;

/// <summary>Cloudflare, from what it publishes without a sign-in: incidents, maintenance, and the state of its services and data centres.</summary>
public sealed class CloudflarePlugin : IOpsPlugin
{
    public const string PluginId = "cloudflare";

    public string Id => PluginId;

    public string Name => "Cloudflare";

    public string Description =>
        "Cloudflare's public status: incidents, maintenance, and the state of each service and data centre. Also explains Cloudflare error codes and host names, and tells its answers from your server's in health checks. Needs no account or sign-in.";

    public string Group => PluginGroups.Clouds;

    public IReadOnlyList<NavItem> NavItems => [new("Cloudflare status", "cloudflare/status", "CloudCheckmark", 42) { Group = Name }];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<CloudflareStatusClient>();
        services.AddSingleton<IErrorKnowledge, CloudflareErrorKnowledge>();
        services.AddSingleton<IEdgeDetector, CloudflareEdge>();
        services.AddSingleton<IServiceHealthProvider, CloudflareHealth>();
        services.AddSingleton<IOverviewCards, CloudflareCards>();
    }
}

public sealed class CloudflareCards : IOverviewCards
{
    public const string Status = "cloudflare.status";

    public IReadOnlyList<CardKind> Kinds { get; } =
    [
        new(Status, "Cloudflare status", "Cloudflare's overall state, and the incidents and maintenance affecting what you follow.", typeof(CloudflareStatusCard))
        {
            Href = _ => "cloudflare/status", CheckId = "core.provider-health",
        },
    ];
}

/// <summary>Feeds the provider health check, the Overview and the Timeline with what you follow.</summary>
public sealed class CloudflareHealth(CloudflareStatusClient client, SettingsService settings, TimeProvider time) : IServiceHealthProvider
{
    public const string Source = "Cloudflare status";

    public string Provider => ProviderNames.Cloudflare;

    public string SourceName => Source;

    public bool NeedsScopes => false;

    private CloudflareSettings Settings => settings.Plugin<CloudflareSettings>(CloudflarePlugin.PluginId);

    public async Task<ProviderResult<IReadOnlyList<HealthEvent>>> ListEventsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan history, CancellationToken cancellationToken)
    {
        var status = await client.GetAsync(cancellationToken);
        return new ProviderResult<IReadOnlyList<HealthEvent>>(CloudflareStatusRules.Events(status, Settings, time.GetUtcNow() - history), status.BlindSpots);
    }

    public async Task<ProviderResult<IReadOnlyList<ResourceHealthStatus>>> ListUnhealthyResourcesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var status = await client.GetAsync(cancellationToken);
        return new ProviderResult<IReadOnlyList<ResourceHealthStatus>>(CloudflareStatusRules.Unexplained(status, Settings)
            .Select(c => new ResourceHealthStatus(Provider, c.Id, c.State == ComponentState.MajorOutage ? "Unavailable" : "Degraded", SourceName)
            {
                DisplayName = $"Cloudflare {c.Name}",
                ResourceType = c.IsDataCentre ? "data centre" : "service",
                Summary = $"Cloudflare's status page shows this {(c.IsDataCentre ? "data centre" : "service")} as {CloudflareStatusRules.Label(c.State)}, with no open incident that explains it.",
            }).ToList(), []);
    }

    public IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes) => [$"curl {CloudflareStatusClient.Api}summary.json"];
}
