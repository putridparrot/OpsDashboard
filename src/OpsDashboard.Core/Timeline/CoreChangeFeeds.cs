using OpsDashboard.Core.Alerts;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Timeline;

/// <summary>Each time a monitoring alert fired (every provider's alerts), as a sign of trouble on the Timeline.</summary>
public sealed class AlertChangeFeed(AlertService alerts, TimeProvider time) : IChangeFeed
{
    public string Name => "Alerts fired";

    public async Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (!alerts.HasProviders || time.GetUtcNow() - to > AlertRules.MaxHistory)
            return new ProviderResult<IReadOnlyList<ChangeEvent>>([], []); // nothing kept that far back

        var overview = await alerts.GetAsync([environment], time.GetUtcNow() - from, cancellationToken);
        IReadOnlyList<ChangeEvent> events = overview.Alerts
            .Where(a => a.Start >= from && a.Start <= to)
            .Select(a => new ChangeEvent(a.Start, ChangeKind.Alert, $"Alert fired: {a.Name} on {a.TargetDisplay}{(a.SeverityLabel.Length > 0 ? $" ({a.SeverityLabel})" : "")}", Name)
            {
                Severity = a.Severity,
                Detail = string.Join(" ", new[] { a.ConditionSummary, a.Resolved is { } r ? $"Resolved {r.ToLocalTime():HH:mm}." : a.StillFiring ? "Still firing." : "" }.Where(s => s.Length > 0)),
                Link = a.Link,
                Href = AlertLinks.Page(a.Provider, a.Name),
                ResourceId = a.TargetId.Length > 0 ? a.TargetId : null,
            })
            .ToList();
        return new ProviderResult<IReadOnlyList<ChangeEvent>>(events, overview.BlindSpots);
    }
}

/// <summary>Provider service issues, maintenance and advisories, from when their impact started.</summary>
public sealed class ProviderHealthChangeFeed(ServiceHealthService health) : IChangeFeed
{
    public string Name => "Provider health";

    public async Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (!health.HasProviders)
            return new ProviderResult<IReadOnlyList<ChangeEvent>>([], []);

        var overview = await health.GetAsync([environment], cancellationToken);
        IReadOnlyList<ChangeEvent> events = overview.Events
            .Where(e => (e.Start ?? e.LastUpdated) is { } at && at >= from && at <= to)
            .Select(e => new ChangeEvent((e.Start ?? e.LastUpdated)!.Value, ChangeKind.ProviderHealth, Title(e), Name)
            {
                Severity = e.Kind switch { HealthEventKind.ServiceIssue => Severity.Error, HealthEventKind.SecurityAdvisory => Severity.Warning, _ => Severity.Info },
                Detail = string.Join("; ", new[]
                {
                    e.Services.Count > 0 ? string.Join(", ", e.Services) : null,
                    e.Regions.Count > 0 ? string.Join(", ", e.Regions) : null,
                    e.Active ? "still active" : "resolved",
                }.OfType<string>()),
                Href = $"{e.Provider}/status",
            })
            .ToList();
        return new ProviderResult<IReadOnlyList<ChangeEvent>>(events, overview.BlindSpots);
    }

    private static string Title(HealthEvent e) => e.Kind switch
    {
        HealthEventKind.ServiceIssue => $"Service issue: {e.Title}",
        HealthEventKind.PlannedMaintenance => $"Planned maintenance: {e.Title}",
        HealthEventKind.SecurityAdvisory => $"Security advisory: {e.Title}",
        _ => $"Advisory: {e.Title}",
    };
}
