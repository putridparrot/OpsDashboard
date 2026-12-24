using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Snapshots;

namespace OpsDashboard.Plugins.Environments;

/// <summary>Takes a snapshot of each environment, and reports what was removed or resized since the day before.</summary>
public sealed class SnapshotCheck(SnapshotService snapshots, ExplanationEngine explanations) : IMonitorTask
{
    private static readonly TimeSpan CompareWith = TimeSpan.FromHours(24);

    public string Id => "environments.snapshot";

    public string Name => "Environment snapshots";

    public string Description =>
        "Takes a snapshot of each environment's resources and daily cost, and flags resources removed or resized since the day before.";

    public TimeSpan Interval => TimeSpan.FromHours(12);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var findings = new List<FindingReport>();
        var blindSpots = new List<BlindSpot>();
        foreach (var environment in context.Environments.Where(snapshots.Covers))
        {
            try
            {
                var current = await snapshots.TakeAsync(environment, cancellationToken);
                blindSpots.AddRange(current.BlindSpots.Named(environment));
                if (SnapshotService.Baseline(snapshots.List(environment), current.TakenAt, CompareWith) is { } summary && snapshots.Get(summary.Id) is { } baseline)
                    findings.AddRange(SnapshotFindings.Changes(snapshots.Compare(baseline, current), baseline, current));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var why = explanations.Explain(ex, $"Taking a snapshot of {environment.Name}");
                blindSpots.Add(new BlindSpot("Environment snapshots", environment.Name, why.Summary, why));
            }
        }
        return new MonitorResult(findings, blindSpots);
    }
}

/// <summary>
/// Judges the cost in each environment's latest snapshot. Its own check, as cost that can't be read mustn't keep findings about
/// resources open. Nothing is read from the cloud here.
/// </summary>
public sealed class CostCheck(SnapshotService snapshots) : IMonitorTask
{
    public string Id => "environments.cost";

    public string Name => "Cost";

    public string Description =>
        "Looks at the daily cost in each environment's latest snapshot: resource groups that cost much more than their 7-day average, and services that started costing money.";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var findings = new List<FindingReport>();
        var blindSpots = new List<BlindSpot>();
        foreach (var environment in context.Environments)
        {
            if (snapshots.List(environment) is not [var newest, ..] || snapshots.Get(newest.Id) is not { } snapshot)
                continue;
            findings.AddRange(SnapshotFindings.Cost(snapshots.CostAlerts(snapshot), environment));
            blindSpots.AddRange(snapshot.CostBlindSpots.Named(environment));
        }
        return Task.FromResult(new MonitorResult(findings, blindSpots));
    }
}

/// <summary>Turns differences and cost alerts into findings. Pure, so it's unit tested.</summary>
public static class SnapshotFindings
{
    /// <summary>More than this at once is one event (a deployment, a clean-up), not that many problems.</summary>
    private const int MaxEach = 15;

    /// <summary>A warning for each resource removed or resized. Additions and other edits are only in the page, the Timeline and the digest.</summary>
    public static IEnumerable<FindingReport> Changes(SnapshotDiff diff, Snapshot before, Snapshot after)
    {
        var significant = diff.Removed.Select(c => (Change: c, Verb: "removed"))
            .Concat(diff.Modified.Where(c => c.Significant).Select(c => (Change: c, Verb: "resized or moved"))).ToList();
        foreach (var (change, verb) in significant.Take(MaxEach))
        {
            var r = change.Resource;
            yield return new FindingReport($"change|{after.EnvironmentId}|{verb}|{r.Id.ToLowerInvariant()}", Severity.Warning, $"{r.Name} was {verb} ({r.ShortType})",
                $"{string.Join("\n", change.Changes)}\nBetween the snapshots of {Local(before.TakenAt)} and {Local(after.TakenAt)}.")
            {
                Provider = r.Provider, ResourceId = r.Id, EnvironmentName = after.EnvironmentName,
            };
        }
        if (significant.Count > MaxEach)
        {
            yield return new FindingReport($"changes|{after.EnvironmentId}", Severity.Warning, $"{significant.Count - MaxEach} more resources removed or resized in {after.EnvironmentName}",
                $"Between the snapshots of {Local(before.TakenAt)} and {Local(after.TakenAt)}. The Changes and cost page lists them all.") { EnvironmentName = after.EnvironmentName };
        }
    }

    public static IEnumerable<FindingReport> Cost(IEnumerable<CostAlert> alerts, EnvironmentDefinition environment) => alerts.Select(a =>
        // The same key while it lasts, so it's one finding rather than one a day.
        new FindingReport($"cost|{environment.Id}|{a.Kind}|{a.ScopeId}|{a.Group}|{a.Service}".ToLowerInvariant(), a.Severity, a.Title, a.Detail) { EnvironmentName = environment.Name });

    /// <summary>Blind spots that name their environment, so they only hold back that one's findings.</summary>
    internal static IEnumerable<BlindSpot> Named(this IEnumerable<BlindSpot> spots, EnvironmentDefinition environment) =>
        spots.Select(b => b.What.Contains(environment.Name, StringComparison.OrdinalIgnoreCase) ? b : b with { What = $"{b.What} ({environment.Name})" });

    private static string Local(DateTimeOffset at) => at.ToLocalTime().ToString("ddd d MMM HH:mm");
}

/// <summary>The digest's cost and inventory, from the latest snapshots: nothing is read from the cloud.</summary>
public sealed class SnapshotDigest(SnapshotService snapshots) : IDigestContributor
{
    public int Order => 50;

    public Task<DigestSection?> GetSectionAsync(DigestScope scope, CancellationToken cancellationToken)
    {
        var latest = scope.Environments.Select(e => (Environment: e, Snapshots: snapshots.List(e))).Where(x => x.Snapshots.Count > 0).ToList();
        if (latest.Count == 0)
            return Task.FromResult<DigestSection?>(null);

        var items = new List<DigestItem>();
        foreach (var (environment, list) in latest)
        {
            var href = $"environments?env={Uri.EscapeDataString(environment.Name)}";
            var newest = list[0];
            var changes = list.Where(s => s.TakenAt >= scope.Since && s.Changes is { Total: > 0 }).Select(s => s.Changes!).ToList();
            if (changes.Count > 0)
            {
                items.Add(new DigestItem(Severity.Info, $"Resources: {new SnapshotChangeCounts(scope.Since, changes.Sum(c => c.Added), changes.Sum(c => c.Removed), changes.Sum(c => c.Modified), "")}")
                {
                    Detail = changes[0].Examples, Href = href, EnvironmentName = environment.Name,
                });
            }
            if (snapshots.Get(newest.Id) is { } snapshot)
                items.AddRange(snapshots.CostAlerts(snapshot).Select(a => new DigestItem(a.Severity, a.Title) { Detail = a.Detail, Href = $"{href}&tab=cost", EnvironmentName = environment.Name }));
            if (newest.MonthToDate.Count > 0)
            {
                items.Add(new DigestItem(Severity.Info, $"Cost this month: {string.Join(" + ", newest.MonthToDate)}")
                {
                    Detail = $"From the snapshot of {newest.TakenAt.ToLocalTime():ddd HH:mm}", Href = $"{href}&tab=cost", EnvironmentName = environment.Name,
                });
            }
        }
        var jumps = items.Count(i => i.Severity >= Severity.Warning);
        return Task.FromResult<DigestSection?>(new DigestSection("Changes and cost", "Money")
        {
            Summary = jumps == 0 ? "No cost jumps" : $"{jumps} cost jump{(jumps == 1 ? "" : "s")}",
            NeedsAttention = items.Any(i => i.Severity >= Severity.Error),
            Href = "environments",
            Items = items.OrderByDescending(i => i.Severity).ToList(),
        });
    }
}
