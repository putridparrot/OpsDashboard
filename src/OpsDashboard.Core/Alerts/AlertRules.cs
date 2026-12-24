using System.Globalization;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Alerts;

/// <summary>Grouping, describing and raising alerts. Pure, so it's unit tested.</summary>
public static class AlertRules
{
    /// <summary>How far back alerts can be read (Azure Resource Graph keeps fired alerts for 30 days).</summary>
    public static readonly TimeSpan MaxHistory = TimeSpan.FromDays(30);

    /// <summary>
    /// A rule whose latest firing is older than this isn't kept as a finding, even if still "fired": stateless alerts
    /// stay fired until someone closes them, which is often never.
    /// </summary>
    public static readonly TimeSpan MaxFindingAge = TimeSpan.FromDays(7);

    public static TimeSpan Clamp(TimeSpan history) =>
        history < TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : history > MaxHistory ? MaxHistory : history;

    /// <summary>Repeat firings grouped by rule and target: still firing first, then worst, then latest.</summary>
    public static IReadOnlyList<AlertGroup> Group(IEnumerable<CloudAlert> alerts) =>
        alerts
            .GroupBy(a => a.GroupKey)
            .Select(g => new AlertGroup(g.Key, g.OrderByDescending(a => a.Start).ToList()))
            .OrderByDescending(g => g.StillFiring)
            .ThenByDescending(g => g.Severity)
            .ThenByDescending(g => g.Last)
            .ToList();

    /// <summary>"Fired 4 times between Mon 27 Oct 09:12 and Tue 28 Oct 10:40, still firing".</summary>
    public static string Describe(AlertGroup g)
    {
        static string At(DateTimeOffset t) => t.ToLocalTime().ToString("ddd dd MMM HH:mm", CultureInfo.InvariantCulture);
        var times = g.Count == 1 ? "Fired once" : $"Fired {g.Count} times";
        var when = g.Count == 1 ? $"at {At(g.Last)}" : $"between {At(g.First)} and {At(g.Last)}";
        return $"{times} {when}, {(g.StillFiring ? "still firing" : "resolved or closed")}";
    }

    /// <summary>The text the likely-cause rules read: name, description, target, what the condition found and the query.</summary>
    public static string ErrorText(CloudAlert a) => string.Join("\n", new[]
    {
        $"Alert '{a.Name}' ({a.SeverityLabel}, {a.MonitorService}) on {a.TargetDisplay}{(a.TargetType.Length > 0 ? $" ({a.TargetType})" : "")}.",
        a.Description,
        a.ConditionSummary,
        a.Query is { Length: > 1000 } q ? q[..1000] + "…" : a.Query ?? "",
    }.Where(s => s.Length > 0));

    /// <summary>One finding per rule and target that's still firing and fired recently; it clears when the alert resolves or is closed.</summary>
    public static IReadOnlyList<FindingReport> Findings(IEnumerable<AlertGroup> groups, DateTimeOffset now) =>
        groups
            .Where(g => g.StillFiring && now - g.Last <= MaxFindingAge)
            .Select(g =>
            {
                var a = g.Current;
                var label = a.SeverityLabel.Length > 0 ? $" ({a.SeverityLabel})" : "";
                var detail = string.Join("\n\n", new[]
                {
                    $"{Describe(g)}.{(a.MonitorService.Length > 0 ? $" {a.MonitorService}." : "")}",
                    a.Description,
                    a.ConditionSummary,
                }.Where(s => s.Length > 0));
                var evidence = new List<EvidenceLink> { new("All alerts", AlertLinks.Page(a.Provider, a.Name)) };
                if (a.Link is { } link)
                    evidence.Add(new EvidenceLink("Open the alert in the portal", link));
                if (a.ResultsLink is { } results)
                    evidence.Add(new EvidenceLink("See the query's results", results));
                return new FindingReport($"alert/{g.Key}", g.Severity, $"Alert: {a.Name} on {a.TargetDisplay}{label}", detail)
                {
                    Provider = a.Provider,
                    ResourceId = a.TargetId.Length > 0 ? a.TargetId : null,
                    EnvironmentName = a.EnvironmentName,
                    Explanation = new Explanation("alert.firing", "An alert rule is firing",
                        a.KindExplanation.Length > 0 ? a.KindExplanation : "A monitoring rule's condition is true for this resource.",
                        ["Look at the target around the time it started firing.",
                         "It clears here when the alert resolves, or when someone closes it in the portal."]),
                    Evidence = evidence,
                };
            })
            .ToList();
}

public static class AlertLinks
{
    /// <summary>The app's alerts page for a provider, filtered to one alert's name.</summary>
    public static string Page(string provider, string? filter = null) =>
        $"{provider}/alerts" + (string.IsNullOrEmpty(filter) ? "" : $"?q={Uri.EscapeDataString(filter)}");
}
