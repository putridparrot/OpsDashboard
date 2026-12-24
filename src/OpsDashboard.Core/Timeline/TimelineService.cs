using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Timeline;

public sealed record TimelineResult(IReadOnlyList<ChangeEvent> Events, IReadOnlyList<string> Sources, IReadOnlyList<BlindSpot> BlindSpots, DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// Everything that happened in a time range on one line: each plugin's changes (Azure's change log, Kubernetes
/// rollouts, alerts, outages) and findings as they were first raised. Lining these up is most of the work of finding
/// what caused an incident.
/// </summary>
public sealed class TimelineService(IEnumerable<IChangeFeed> feeds, FindingService findings, ExplanationEngine explanations)
{
    public const string FindingsSource = "Findings";
    private readonly IReadOnlyList<IChangeFeed> _feeds = feeds.ToList();

    public IReadOnlyList<string> Sources => [.. _feeds.Select(f => f.Name), FindingsSource];

    /// <summary>The last timeline built (on the Timeline page), for the Overview.</summary>
    public TimelineResult? Latest { get; private set; }

    public async Task<TimelineResult> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var (changes, blindSpots) = await ChangeService.ReadAsync(_feeds, explanations, environments, from, to, cancellationToken);

        var names = environments.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var raised = findings.All()
            .Where(f => f.FirstSeen >= from && f.FirstSeen <= to && TimelineRules.InEnvironments(f.EnvironmentName, names))
            .Select(f => new ChangeEvent(f.FirstSeen, ChangeKind.Finding, f.Title, FindingsSource)
            {
                Severity = f.Severity,
                Detail = f.Occurrences > 1 ? $"Seen {f.Occurrences} times since" : null,
                Href = $"findings?key={Uri.EscapeDataString(f.Key)}",
                ResourceId = f.ResourceId,
                EnvironmentName = f.EnvironmentName,
            });

        var events = TimelineRules.Merge(changes.Concat(raised));
        return Latest = new TimelineResult(events, Sources, blindSpots, from, to);
    }
}
