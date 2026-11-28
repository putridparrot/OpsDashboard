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
        var calls = environments.SelectMany(env => _feeds.Select(feed => (Env: env, Feed: feed))).ToList();
        var results = await Task.WhenAll(calls.Select(async c =>
        {
            try
            {
                var result = await c.Feed.ListChangesAsync(c.Env, from, to, cancellationToken);
                return (Events: result.Value.Select(e => e with { EnvironmentName = c.Env.Name }).ToList(), result.BlindSpots);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var why = explanations.Explain(ex, $"Reading {c.Feed.Name}");
                return (Events: new List<ChangeEvent>(), BlindSpots: (IReadOnlyList<BlindSpot>)[new BlindSpot(c.Feed.Name, $"{c.Env.Name} changes", why.Summary, why)]);
            }
        }));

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

        var events = TimelineRules.Merge(results.SelectMany(r => r.Events).Where(e => e.At >= from && e.At <= to).Concat(raised));
        return Latest = new TimelineResult(events, Sources, results.SelectMany(r => r.BlindSpots).ToList(), from, to);
    }
}
