using OpsDashboard.Core.Alerts;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Expiry;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Pipelines;

namespace OpsDashboard.Plugins.Health;

/// <summary>The digest's look-ahead: what expires within the warning window.</summary>
public sealed class ExpiryDigest(ExpiryService expiry, TimeProvider time) : IDigestContributor
{
    public int Order => 30;

    public async Task<DigestSection?> GetSectionAsync(DigestScope scope, CancellationToken cancellationToken)
    {
        if (!expiry.HasProviders && expiry.Options.TlsHosts.Count == 0)
            return null;
        var result = await expiry.GetAsync(scope.Environments.Where(expiry.Covers).ToList(), includeAccountWide: true, cancellationToken);
        return Section(ExpiryService.Due(result.Items, time.GetUtcNow(), expiry.Options), time.GetUtcNow(), expiry.Options.WarnDays);
    }

    public static DigestSection Section(IReadOnlyList<(ExpiringItem Item, Severity Severity)> due, DateTimeOffset now, int warnDays) =>
        new("Expiring soon", "CalendarError")
        {
            Summary = due.Count == 0 ? $"Nothing expires in the next {warnDays} days" : $"{due.Count(d => d.Severity == Severity.Critical)} expired, {due.Count(d => d.Severity != Severity.Critical)} expiring within {warnDays} days",
            NeedsAttention = due.Any(d => d.Severity >= Severity.Error),
            Href = "expiry",
            Items = due.Select(d => new DigestItem(d.Severity, $"{d.Item.Kind} {d.Item.Name} ({d.Item.Container})")
            {
                Detail = ExpiryRules.Describe(d.Item, now),
                EnvironmentName = d.Item.EnvironmentName,
                Href = "expiry",
            }).ToList(),
        };
}

/// <summary>The digest's background jobs: failed runs in the period, including ones that have since recovered.</summary>
public sealed class JobsDigest(PipelineService pipelines) : IDigestContributor
{
    public int Order => 31;

    public async Task<DigestSection?> GetSectionAsync(DigestScope scope, CancellationToken cancellationToken)
    {
        var environments = scope.Environments.Where(pipelines.Covers).ToList();
        if (environments.Count == 0)
            return null;
        var result = await pipelines.GetAsync(environments, cancellationToken);
        return Section(result.Items, scope.Since);
    }

    public static DigestSection Section(IReadOnlyList<JobRun> runs, DateTimeOffset since)
    {
        var jobs = BackgroundJobRules.Group(runs.Where(r => r.Start >= since));
        var failing = jobs.Where(j => j.Runs.Any(r => r.Failed)).ToList();
        return new DigestSection("Background jobs", "ArrowRepeatAll")
        {
            Summary = $"{jobs.Sum(j => j.Runs.Count):N0} runs of {jobs.Count} jobs, {failing.Count} with failures",
            NeedsAttention = failing.Any(j => j.Latest.Failed),
            Href = "jobs",
            Items = failing.OrderByDescending(j => j.Latest.Failed).ThenByDescending(j => j.Runs.Count(r => r.Failed)).Select(j =>
            {
                var failed = j.Runs.Count(r => r.Failed);
                return new DigestItem(j.Latest.Failed ? Severity.Error : Severity.Warning, $"{j.Name} ({j.Kind} {j.Resource})")
                {
                    Detail = $"{failed} of {j.Runs.Count} run{(j.Runs.Count == 1 ? "" : "s")} failed; {(j.Latest.Failed ? "the latest failed" : "it has recovered")}",
                    EnvironmentName = j.EnvironmentName,
                    Href = $"jobs?env={Uri.EscapeDataString(j.EnvironmentName)}&q={Uri.EscapeDataString(j.Name)}",
                    At = j.Runs.First(r => r.Failed).Start,
                };
            }).ToList(),
        };
    }
}

/// <summary>The digest's alerts: what fired in the period, still firing first.</summary>
public sealed class AlertsDigest(AlertService alerts) : IDigestContributor
{
    public int Order => 32;

    public async Task<DigestSection?> GetSectionAsync(DigestScope scope, CancellationToken cancellationToken)
    {
        var environments = scope.Environments.Where(alerts.Covers).ToList();
        if (environments.Count == 0)
            return null;
        var days = (int)Math.Ceiling((DateTimeOffset.UtcNow - scope.Since).TotalDays);
        var result = await alerts.GetAsync(environments, Math.Clamp(days, 1, 30), cancellationToken);
        return Section(result.Items, scope.Since);
    }

    public static DigestSection Section(IReadOnlyList<CloudAlert> alerts, DateTimeOffset since)
    {
        var groups = AlertRules.Group(alerts.Where(a => a.Start >= since || a.IsFiring));
        return new DigestSection("Alerts", "Alert")
        {
            Summary = $"{groups.Count} alert rule{(groups.Count == 1 ? "" : "s")} fired, {groups.Count(g => g.StillFiring)} still firing",
            NeedsAttention = groups.Any(g => g.StillFiring && g.Severity >= Severity.Error),
            Href = "alerts",
            Items = groups.Select(g => new DigestItem(g.StillFiring ? g.Severity : Severity.Info, $"{g.Latest.Name} on {g.Latest.TargetDisplay}")
            {
                Detail = AlertRules.Describe(g),
                EnvironmentName = g.EnvironmentName,
                Href = $"alerts?env={Uri.EscapeDataString(g.EnvironmentName)}&q={Uri.EscapeDataString(g.Latest.Name)}",
                At = g.Last,
            }).ToList(),
        };
    }
}
