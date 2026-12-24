using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Plugins.Telemetry;

/// <summary>Raises findings for new exception types and for resolved issues that a new version brought back.</summary>
public sealed class IssueWatchCheck(TelemetryService telemetry, ServiceCatalogService catalog, SettingsService settings) : IMonitorTask
{
    public string Id => "telemetry.issues";

    public string Name => "Issues (new and regressed exceptions)";

    public string Description =>
        "Groups exceptions into issues and raises a finding for each new issue (first seen in the last day, at least a few times) and each resolved " +
        "issue that a different version has hit again. Issues only from services hidden in the catalogue are ignored.";

    public TimeSpan Interval => TimeSpan.FromMinutes(15);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var minimum = settings.Plugin<TelemetrySettings>(TelemetryPlugin.PluginId).NewIssueMinimum;
        var hidden = catalog.HiddenNames();
        var findings = new List<FindingReport>();
        var blindSpots = new List<BlindSpot>();
        foreach (var environment in context.Environments.Where(telemetry.Covers))
        {
            var issues = await telemetry.GetIssuesAsync(environment, cancellationToken);
            blindSpots.AddRange(issues.BlindSpots);
            var states = telemetry.GetIssueStates(environment);
            foreach (var issue in issues.Value.Where(i => !IssueRules.OnlyFromHidden(i, hidden)))
            {
                var status = IssueRules.StatusOf(issue, states.GetValueOrDefault(issue.ProblemId), context.Now);
                if (IssueRules.Finding(environment.Name, issue, status, minimum) is { } finding)
                    findings.Add(finding);
            }
        }
        return new MonitorResult(findings, blindSpots);
    }
}

/// <summary>Requests and dependency calls that got much slower than the week before.</summary>
public sealed class SlowdownCheck(TelemetryService telemetry, ServiceCatalogService catalog, SettingsService settings) : IMonitorTask
{
    public string Id => "telemetry.slowdowns";

    public string Name => "Slowdowns";

    public string Description =>
        "Compares each request and dependency call's P50 and P95 over the last 24 hours with the 7 days before, and raises those that got " +
        "half as slow again and at least 100 ms slower (an error at 3× and 500 ms). Thresholds are in the plugin's settings.";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var options = settings.Plugin<TelemetrySettings>(TelemetryPlugin.PluginId).Performance();
        var hidden = catalog.HiddenNames();
        var findings = new List<FindingReport>();
        var blindSpots = new List<BlindSpot>();
        foreach (var environment in context.Environments.Where(telemetry.Covers))
        {
            var report = await telemetry.GetPerformanceAsync(environment, options, cancellationToken);
            blindSpots.AddRange(report.BlindSpots);
            findings.AddRange(report.Value.Slowdowns.Where(s => !hidden.Contains(s.Group.Role)).Select(s => TelemetryFindings.Slowdown(environment.Name, s)));
        }
        return new MonitorResult(findings, blindSpots);
    }
}

/// <summary>Services burning their error budget fast enough to miss their target, or that already missed it.</summary>
public sealed class ServiceTargetCheck(TelemetryService telemetry) : IMonitorTask
{
    public string Id => "telemetry.slo";

    public string Name => "Service targets (error budgets)";

    public string Description =>
        "Checks the availability and latency targets set in the service catalogue. Raises a finding when the error budget is being spent fast " +
        "enough to miss the target (14× over the last hour: error; 6× over 6 hours: warning) or is already spent. Fewer false alarms than fixed thresholds.";

    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var services = telemetry.TargetedServices();
        if (services.Count == 0)
            return MonitorResult.Empty;
        var windows = services.ToDictionary(s => s.Name, s => s.Target!.WindowDays, StringComparer.OrdinalIgnoreCase);
        var findings = new List<FindingReport>();
        var blindSpots = new List<BlindSpot>();
        foreach (var environment in context.Environments.Where(telemetry.Covers))
        {
            var result = await telemetry.GetSloAsync(environment, cancellationToken);
            blindSpots.AddRange(result.BlindSpots);
            findings.AddRange(result.Value.Select(s => TelemetryFindings.Slo(s, windows.GetValueOrDefault(s.Service, 30))).OfType<FindingReport>());
        }
        return new MonitorResult(findings, blindSpots);
    }
}

/// <summary>
/// Telemetry that shouldn't be there: new service names, apps with no name, and apps serving requests on localhost
/// (someone's machine using the environment's connection string).
/// </summary>
public sealed class StrayTelemetryCheck(TelemetryService telemetry, ServiceCatalogService catalog, SettingsService settings) : IMonitorTask
{
    public string Id => "telemetry.stray";

    public string Name => "Stray telemetry (new, unnamed or local services)";

    public string Description =>
        "Flags services that start reporting to an environment for the first time, apps with no service name (unknown_service:...), and apps " +
        "serving requests on localhost: someone running locally with the environment's connection string. The first run only records which " +
        "services exist. Services in the catalogue are expected; hidden ones are ignored.";

    public TimeSpan Interval => TimeSpan.FromMinutes(30);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var options = settings.Plugin<TelemetrySettings>(TelemetryPlugin.PluginId);
        var window = TimeSpan.FromHours(Math.Max(options.StrayWindowHours, 0.25));
        var catalogued = catalog.All().SelectMany(s => s.Names).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hidden = catalog.HiddenNames();
        var findings = new List<FindingReport>();
        var blindSpots = new List<BlindSpot>();
        foreach (var environment in context.Environments.Where(telemetry.Covers))
        {
            var recent = await telemetry.GetRecentServicesAsync(environment, window, cancellationToken);
            blindSpots.AddRange(recent.BlindSpots);
            var strict = StrayTelemetryRules.IsStrict(environment.Name, options.StrictEnvironments);
            var known = telemetry.KnownServices(environment);
            findings.AddRange(StrayTelemetryRules.Find(recent.Value.Roles, recent.Value.Local, known, catalogued, hidden, environment.Name, strict)
                .Select(s => TelemetryFindings.Stray(environment.Name, s)));
            // Remember everything seen, so a service is "new" only once. A run that couldn't see anything records nothing.
            if (recent.Value.Roles.Count > 0)
                telemetry.RememberServices(environment, recent.Value.Roles.Select(r => r.Name));
        }
        return new MonitorResult(findings, blindSpots);
    }
}
