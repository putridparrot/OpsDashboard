using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Plugins.Telemetry;

/// <summary>The digest's Issues section: exceptions that first appeared in the period, came back after being resolved, or are climbing.</summary>
public sealed class IssuesDigest(TelemetryService telemetry, ServiceCatalogService catalog, TimeProvider time) : IDigestContributor
{
    public int Order => 10;

    public async Task<DigestSection?> GetSectionAsync(DigestScope scope, CancellationToken cancellationToken)
    {
        var environments = scope.Environments.Where(telemetry.Covers).ToList();
        if (environments.Count == 0)
            return null;
        var hidden = catalog.HiddenNames();
        var now = time.GetUtcNow();
        var seen = new List<(string Environment, IssueSummary Issue, IssueStatus Status)>();
        foreach (var environment in environments)
        {
            var issues = await telemetry.GetIssuesAsync(environment, cancellationToken);
            var states = telemetry.GetIssueStates(environment);
            seen.AddRange(issues.Value
                .Where(i => !IssueRules.OnlyFromHidden(i, hidden))
                .Select(i => (environment.Name, i, IssueRules.StatusOf(i, states.GetValueOrDefault(i.ProblemId), now))));
        }
        return Section(seen, scope.Since);
    }

    /// <summary>New since <paramref name="since"/>, regressed, and trending up (ignored and resolved issues left out).</summary>
    public static DigestSection Section(IReadOnlyList<(string Environment, IssueSummary Issue, IssueStatus Status)> issues, DateTimeOffset since)
    {
        var live = issues.Where(x => x.Status is not (IssueStatus.Ignored or IssueStatus.Resolved)).ToList();
        var regressed = live.Where(x => x.Status == IssueStatus.Regressed).ToList();
        var fresh = live.Where(x => x.Status != IssueStatus.Regressed && x.Issue.FirstSeen >= since).ToList();
        var trending = live.Where(x => x.Status != IssueStatus.Regressed && x.Issue.FirstSeen < since && IssueRules.IsTrendingUp(x.Issue)).ToList();

        DigestItem Item((string Environment, IssueSummary Issue, IssueStatus Status) x, Severity severity, string what) =>
            new(severity, $"{IssueRules.ShortType(x.Issue.Type)} in {(x.Issue.Method.Length > 0 ? x.Issue.Method : "unknown method")}")
            {
                Detail = $"{what}: {x.Issue.Last24h:N0} in the last day, {x.Issue.Users:N0} user{(x.Issue.Users == 1 ? "" : "s")}",
                EnvironmentName = x.Environment,
                Href = IssueRules.Href(x.Environment, x.Issue.ProblemId),
                At = x.Issue.FirstSeen,
            };

        return new DigestSection("Issues", "Bug")
        {
            Summary = $"{fresh.Count} new, {regressed.Count} came back, {trending.Count} trending up",
            NeedsAttention = regressed.Count > 0 || fresh.Any(x => x.Issue.Users >= IssueRules.ManyUsers),
            Href = "issues",
            Items =
            [
                .. regressed.OrderByDescending(x => x.Issue.Last24h).Select(x => Item(x, Severity.Error, "came back")),
                .. fresh.OrderByDescending(x => x.Issue.Users).ThenByDescending(x => x.Issue.Last24h)
                    .Select(x => Item(x, x.Issue.Users >= IssueRules.ManyUsers ? Severity.Error : Severity.Warning, "new")),
                .. trending.OrderByDescending(x => x.Issue.Last24h).Select(x => Item(x, Severity.Warning, "trending up")),
            ],
        };
    }
}
