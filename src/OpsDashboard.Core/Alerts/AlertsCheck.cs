using OpsDashboard.Core.Monitoring;

namespace OpsDashboard.Core.Alerts;

/// <summary>Background check: alerts still firing become findings; resolved or closed ones clear.</summary>
public sealed class AlertsCheck(AlertService alerts) : IMonitorTask
{
    public string Id => "core.alerts";

    public string Name => "Alerts";

    public string Description =>
        "Alerts from the cloud's own monitoring rules that are still firing in your environments (on Azure: log search, metric, " +
        "activity log, smart detection such as Failure Anomalies, Site Recovery…), one finding per rule and target. When the alert " +
        "resolves, or someone closes it, the finding clears. Never acknowledges or closes anything.";

    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        if (!alerts.HasProviders)
            return MonitorResult.Empty;

        var overview = await alerts.GetAsync(context.Environments, AlertRules.MaxFindingAge, cancellationToken);
        alerts.Latest = overview;
        return new MonitorResult(AlertRules.Findings(overview.Groups, context.Now), overview.BlindSpots);
    }
}
