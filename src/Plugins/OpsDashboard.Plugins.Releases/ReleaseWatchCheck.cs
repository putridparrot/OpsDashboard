using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Releases;

namespace OpsDashboard.Plugins.Releases;

/// <summary>Spots new versions as they roll out and raises a finding when one makes things worse.</summary>
public sealed class ReleaseWatchCheck(ReleaseService releases) : IMonitorTask
{
    public string Id => "releases.watch";

    public string Name => "Releases";

    public string Description =>
        "Spots new versions of each service from its telemetry, compares failures, response times, exceptions and outgoing calls in the hour before " +
        "and after, and raises a finding when a release made things worse. It clears when another version takes over, or after a day.";

    public TimeSpan Interval => TimeSpan.FromMinutes(10);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var check = await releases.CheckAsync(context.Environments, cancellationToken);
        var current = context.Environments.ToDictionary(e => e.Id, releases.GetVersions);
        var findings = releases.List(context.Environments)
            .Select(r => ReleaseAnalyzer.Finding(r, current[r.EnvironmentId]?.Services.GetValueOrDefault(r.Service)?.Current, context.Now))
            .OfType<FindingReport>()
            .ToList();
        // A release whose comparison couldn't be read is a gap too.
        var unread = check.Evaluated.Where(r => r.Problem is not null)
            .Select(r => new BlindSpot("Releases", $"{r.EnvironmentName}: {r.Title}", r.Problem!.Summary, r.Problem));
        return new MonitorResult(findings, [.. check.BlindSpots, .. unread]);
    }
}

/// <summary>The digest's Releases section: verdicts on what was released in the period, the worst first.</summary>
public sealed class ReleasesDigest(ReleaseService releases) : IDigestContributor
{
    public int Order => 15;

    public Task<DigestSection?> GetSectionAsync(DigestScope scope, CancellationToken cancellationToken) =>
        Task.FromResult(Section(releases.List(scope.Environments).Where(r => r.DetectedAt >= scope.Since).ToList()));

    /// <summary>Null when nothing was released: the Changes section covers the other deployments.</summary>
    public static DigestSection? Section(IReadOnlyList<Release> period)
    {
        if (period.Count == 0)
            return null;
        var degraded = period.Count(r => r.Status == ReleaseStatus.Degraded);
        var rollbacks = period.Count(r => r.IsRollback);
        return new DigestSection("Releases", "Rocket")
        {
            Summary = $"{period.Count} release{(period.Count == 1 ? "" : "s")}, {degraded} made things worse, {rollbacks} rollback{(rollbacks == 1 ? "" : "s")}",
            NeedsAttention = degraded > 0,
            Href = "releases",
            Items = period
                .OrderByDescending(r => r.Status == ReleaseStatus.Degraded).ThenByDescending(r => r.IsRollback).ThenByDescending(r => r.DetectedAt)
                .Take(15)
                .Select(r => new DigestItem(r.Status == ReleaseStatus.Degraded ? Severity.Error : r.IsRollback ? Severity.Warning : Severity.Info,
                    $"{r.Title}{(r.IsRollback ? " (rollback)" : "")}: {ReleaseText.Status(r.Status).ToLowerInvariant()}")
                {
                    Detail = r.Regressions.Count > 0 ? string.Join("; ", r.Regressions.Take(2).Select(x => x.Title)) : r.PreviousVersion is { } previous ? $"was {previous}" : null,
                    Href = r.Href,
                    EnvironmentName = r.EnvironmentName,
                    At = r.DetectedAt,
                })
                .ToList(),
        };
    }
}

public static class ReleaseText
{
    public static string Status(ReleaseStatus status) => status switch
    {
        ReleaseStatus.Healthy => "Healthy",
        ReleaseStatus.Degraded => "Worse",
        ReleaseStatus.NoTraffic => "Too little traffic",
        _ => "Watching",
    };
}
