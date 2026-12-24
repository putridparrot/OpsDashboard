using OpsDashboard.Core.Alerts;
using OpsDashboard.Core.Expiry;
using OpsDashboard.Core.Messaging;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Pipelines;

namespace OpsDashboard.Plugins.Health;

/// <summary>Secrets, certificates and credentials that have expired or expire soon.</summary>
public sealed class ExpiryCheck(ExpiryService expiry) : IMonitorTask
{
    public string Id => "health.expiry";

    public string Name => "Expiring secrets and certificates";

    public string Description =>
        "Reads the expiry dates of vault secrets and certificates (never their values), your app registrations' credentials and the TLS " +
        "certificates of listed hosts and https health checks. Warns 30 days ahead, an error 7 days ahead, critical once expired (days in the settings).";

    public TimeSpan Interval => TimeSpan.FromHours(6);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var environments = context.Environments.Where(expiry.Covers).ToList();
        var result = await expiry.GetAsync(environments, includeAccountWide: true, cancellationToken);
        var findings = ExpiryService.Due(result.Items, context.Now, expiry.Options).Select(x => ExpiryRules.Finding(x.Item, x.Severity, context.Now)).ToList();
        return new MonitorResult(findings, result.BlindSpots);
    }
}

/// <summary>Dead letters, growing backlogs, nearly full queues and entities that aren't active.</summary>
public sealed class MessagingCheck(MessagingService messaging) : IMonitorTask
{
    public string Id => "health.messaging";

    public string Name => "Message queues";

    public string Description =>
        "Reads each queue and subscription's message counts (never the messages) and raises dead letters, backlogs that keep growing, " +
        "queues over 80% full and entities that aren't active. Keeps a short history of the counts on this machine to spot growth.";

    public TimeSpan Interval => TimeSpan.FromMinutes(15);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var environments = context.Environments.Where(messaging.Covers).ToList();
        if (environments.Count == 0)
            return new MonitorResult([], []);
        var result = await messaging.GetAsync(environments, cancellationToken);
        var thresholds = messaging.Thresholds;
        var findings = new List<FindingReport>();
        foreach (var entity in result.Items)
        {
            findings.AddRange(MessagingRules.Evaluate(entity, messaging.History(entity), thresholds).Select(p => MessagingRules.Finding(entity, p)));
            messaging.Record(entity, context.Now);
        }
        return new MonitorResult(findings, result.BlindSpots);
    }
}

/// <summary>Background jobs whose latest run failed, that keep failing, or that stopped running.</summary>
public sealed class BackgroundJobCheck(PipelineService pipelines) : IMonitorTask
{
    public string Id => "health.jobs";

    public string Name => "Background jobs";

    public string Description =>
        "Reads recent pipeline and workflow runs (history only, never inputs or outputs) and raises jobs whose latest run failed, that failed " +
        "three or more times in a day, or that stopped running: nothing for three times their usual interval. Switched-off jobs are left out.";

    public TimeSpan Interval => TimeSpan.FromMinutes(30);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var environments = context.Environments.Where(pipelines.Covers).ToList();
        if (environments.Count == 0)
            return new MonitorResult([], []);
        var result = await pipelines.GetAsync(environments, cancellationToken);
        var findings = BackgroundJobRules.Group(result.Items)
            .Select(job => BackgroundJobRules.Judge(job, context.Now) is { } problem ? BackgroundJobRules.Finding(job, problem) : null)
            .OfType<FindingReport>()
            .ToList();
        return new MonitorResult(findings, result.BlindSpots);
    }
}

/// <summary>The cloud's own alerts that are still firing.</summary>
public sealed class AlertCheck(AlertService alerts) : IMonitorTask
{
    public string Id => "health.alerts";

    public string Name => "Monitoring alerts";

    public string Description =>
        "Reads the alerts the cloud's monitoring raised (Azure Monitor) and raises a finding for each rule still firing on a target, at the alert's " +
        "own severity. Repeat firings of the same rule on the same target are one finding. Alerts are never acknowledged or closed.";

    public TimeSpan Interval => TimeSpan.FromMinutes(15);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var environments = context.Environments.Where(alerts.Covers).ToList();
        if (environments.Count == 0)
            return new MonitorResult([], []);
        var result = await alerts.GetAsync(environments, 1, cancellationToken);
        return new MonitorResult(AlertRules.Group(result.Items).Where(g => g.StillFiring).Select(AlertRules.Finding).ToList(), result.BlindSpots);
    }
}
