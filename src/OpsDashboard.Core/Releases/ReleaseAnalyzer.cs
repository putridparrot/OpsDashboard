using System.Globalization;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Releases;

/// <summary>
/// Compares a service's health before and after a release and decides whether it made things worse. Pure, so it is unit
/// tested; thresholds favour few false alarms over catching every blip.
/// </summary>
public static class ReleaseAnalyzer
{
    /// <summary>How long after a release before a "no problems" verdict is final.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(60);

    /// <summary>How long a degraded release stays a finding, while that version is still the one running.</summary>
    public static readonly TimeSpan FindingFor = TimeSpan.FromHours(24);

    /// <summary>Requests needed on the new version before rates mean anything.</summary>
    public const int MinRequests = 30;

    /// <summary>Adds up what each telemetry resource counted.</summary>
    public static ReleaseMetrics Combine(ReleaseMeasurement m, ReleaseWindow window)
    {
        var exceptions = m.Exceptions
            .GroupBy(x => x.ProblemId)
            .Select(g => new ExceptionChange(g.Key, g.Sum(x => x.After), g.Sum(x => x.BeforeWindow), g.Sum(x => x.Before7d) == 0 && g.Sum(x => x.After) > 0,
                First(g.Select(x => x.Message)) ?? "", First(g.Select(x => x.OperationId)))
            {
                Type = First(g.Select(x => x.Type)),
                InnerType = First(g.Select(x => x.InnerType)),
                InnerMessage = First(g.Select(x => x.InnerMessage)),
            })
            .OrderByDescending(e => e.IsNew).ThenByDescending(e => e.After)
            .ToList();

        var dependencies = m.Dependencies
            .GroupBy(x => x.Target)
            .Select(g => new DependencyChange(g.Key,
                g.Where(x => !x.After).Sum(x => x.Total), g.Where(x => !x.After).Sum(x => x.Failed),
                g.Where(x => x.After).Sum(x => x.Total), g.Where(x => x.After).Sum(x => x.Failed))
            {
                Type = First(g.Select(x => x.Type)),
                // The new version's failures; the old one's when only it failed.
                FailedCodes = (g.Any(x => x.After && x.Codes.Count > 0) ? g.Where(x => x.After) : g).SelectMany(x => x.Codes).Distinct().Take(5).ToList(),
            })
            .OrderByDescending(d => d.AfterPct - d.BeforePct)
            .ToList();

        HealthWindow Side(bool after, long exceptionCount, double minutes)
        {
            var rows = m.Phases.Where(p => p.After == after).ToList();
            // Percentiles can't be added up: take the busiest resource's.
            return new HealthWindow(rows.Sum(p => p.Requests), rows.Sum(p => p.Failures), rows.MaxBy(p => p.Requests)?.P95Ms ?? 0, exceptionCount, minutes);
        }

        return new ReleaseMetrics(
            Side(false, exceptions.Sum(e => e.BeforeWindow), ReleaseWindow.Length.TotalMinutes),
            Side(true, exceptions.Sum(e => e.After), Math.Max(1, (window.End - window.At).TotalMinutes)),
            exceptions, dependencies);
    }

    public static (ReleaseStatus Status, List<Regression> Regressions) Evaluate(ReleaseMetrics m, TimeSpan sinceRelease)
    {
        var regressions = new List<Regression>();
        var enoughTraffic = m.After.Requests >= MinRequests;

        if (enoughTraffic)
        {
            var before = m.Before.FailurePct;
            var after = m.After.FailurePct;
            if (FailureRateUp(m))
            {
                regressions.Add(new Regression(after - before >= 5 ? Severity.Error : Severity.Warning, $"Failure rate up from {Pct(before)} to {Pct(after)}")
                {
                    Detail = $"{m.After.Failures:N0} of {m.After.Requests:N0} requests failed on the new version, against {m.Before.Failures:N0} of {m.Before.Requests:N0} before.",
                });
            }

            if (m.Before.P95Ms > 0 && m.After.P95Ms > m.Before.P95Ms * 1.5 && m.After.P95Ms - m.Before.P95Ms >= 200)
            {
                regressions.Add(new Regression(m.After.P95Ms > m.Before.P95Ms * 3 ? Severity.Error : Severity.Warning,
                    $"Slower: 95th percentile response time up from {Ms(m.Before.P95Ms)} to {Ms(m.After.P95Ms)}"));
            }

            if (m.After.Exceptions >= 10 && m.After.ExceptionsPer1k > Math.Max(1, m.Before.ExceptionsPer1k) * 2)
            {
                regressions.Add(new Regression(Severity.Warning,
                    $"Exceptions up from {Number(m.Before.ExceptionsPer1k)} to {Number(m.After.ExceptionsPer1k)} per 1,000 requests"));
            }
        }

        foreach (var ex in m.Exceptions.Where(e => e.IsNew && e.After >= 3).OrderByDescending(e => e.After).Take(5))
        {
            regressions.Add(new Regression(ex.After >= 50 ? Severity.Error : Severity.Warning, $"New exception: {ex.ProblemId} ({ex.After:N0}×)") { Detail = ex.Message });
        }

        foreach (var dep in m.Dependencies.Where(d => d.Regressed).OrderByDescending(d => d.AfterPct - d.BeforePct).Take(5))
        {
            regressions.Add(new Regression(dep.AfterPct - dep.BeforePct >= 25 ? Severity.Error : Severity.Warning,
                $"Calls to {dep.Target} failing: {Pct(dep.BeforePct)} → {Pct(dep.AfterPct)}")
            {
                Detail = $"{dep.AfterFailed:N0} of {dep.AfterTotal:N0} calls failed on the new version.",
            });
        }

        var status = regressions.Count > 0 ? ReleaseStatus.Degraded
            : sinceRelease < SettleTime ? ReleaseStatus.Watching
            : enoughTraffic ? ReleaseStatus.Healthy
            : ReleaseStatus.NoTraffic;
        return (status, regressions.OrderByDescending(r => r.Severity).ToList());
    }

    /// <summary>Failure rate at least doubled, up a point or more, with 5 or more failures.</summary>
    public static bool FailureRateUp(ReleaseMetrics m) =>
        m.After.Failures >= 5 && m.After.FailurePct - m.Before.FailurePct >= 1 && m.After.FailurePct >= m.Before.FailurePct * 2;

    /// <summary>Whether to compare it (again): still settling, or its last comparison was before the hour was up.</summary>
    public static bool IsDue(Release release, DateTimeOffset now) =>
        now - release.DetectedAt < TimeSpan.FromDays(7)
        && (release.Status == ReleaseStatus.Watching || release.LastChecked is null || release.LastChecked < release.DetectedAt + SettleTime);

    /// <summary>
    /// The finding for a release that made things worse, while it's the version running and for a day; then it clears.
    /// A fix or a rollback replaces the version, which clears it sooner.
    /// </summary>
    public static FindingReport? Finding(Release release, string? currentVersion, DateTimeOffset now)
    {
        if (release.Status != ReleaseStatus.Degraded || release.Regressions.Count == 0 || currentVersion != release.Version || now - release.DetectedAt > FindingFor)
            return null;
        var detail = $"{(release.IsRollback ? "Rolled back" : "Deployed")} {release.DetectedAt.ToLocalTime():dd MMM HH:mm}{(release.PreviousVersion is { } p ? $", replacing {p}" : "")}.\n"
            + string.Join("\n", release.Regressions.Select(r => $"• {r.Title}"));
        return new FindingReport($"release|{release.EnvironmentName}|{release.Service}|{release.Version}", release.Regressions.Max(r => r.Severity),
            $"{release.Title} made things worse: {release.Regressions[0].Title}", detail)
        {
            EnvironmentName = release.EnvironmentName,
            Explanation = new Explanation("releases.degraded", "Worse since this release", string.Join(" ", release.Regressions.Select(r => r.Title + ".")),
            [
                "Open the release: it shows the exceptions and calls behind this, and what went into it.",
                "If it's serious, roll back first and look into it after.",
                "The check compares the old version in the hour before with the new one in the hour after, so something else that changed at the same time can look like the release.",
            ]),
            Evidence = [new EvidenceLink("Open the release", release.Href), new EvidenceLink("Open on the services map", $"services?select={Uri.EscapeDataString(release.Service)}")],
        };
    }

    public static string Pct(double value) => value.ToString(value < 10 ? "0.##" : "0.#", CultureInfo.InvariantCulture) + "%";

    public static string Ms(double ms) => ms >= 1000
        ? (ms / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " s"
        : ms.ToString("0", CultureInfo.InvariantCulture) + " ms";

    public static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    private static string? First(IEnumerable<string> values) => values.FirstOrDefault(v => v.Length > 0);
}
