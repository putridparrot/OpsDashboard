using OpsDashboard.Core.Monitoring;

namespace OpsDashboard.Core.Health;

/// <summary>Background check: provider outages, advisories, maintenance starting soon, and unavailable resources.</summary>
public sealed class ProviderHealthCheck(ServiceHealthService health) : IMonitorTask
{
    public string Id => "core.provider-health";

    public string Name => "Provider health";

    public string Description => "Service issues, security advisories and planned maintenance the cloud provider reports for your subscriptions, and resources it reports as unavailable or degraded.";

    public TimeSpan Interval => TimeSpan.FromMinutes(10);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        if (!health.HasProviders)
            return MonitorResult.Empty;

        var overview = await health.GetAsync(context.Environments, cancellationToken, remember: true);
        return new MonitorResult(HealthRules.Findings(overview, context.Now), overview.BlindSpots);
    }
}
