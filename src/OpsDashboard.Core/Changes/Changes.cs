using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Timeline;

namespace OpsDashboard.Core.Changes;

/// <summary>Changes in these environments, in this time range.</summary>
public sealed record ChangeQuery(IReadOnlyList<EnvironmentDefinition> Environments, DateTimeOffset From, DateTimeOffset To);

public sealed record ChangeList(IReadOnlyList<ChangeEvent> Changes, IReadOnlyList<BlindSpot> BlindSpots);

/// <summary>
/// What changed, for "What changed?" on findings, Investigate, the digest and chart markers: the Timeline's feeds without its signs of
/// trouble (alerts, findings). A feed that fails becomes a blind spot rather than failing the rest.
/// </summary>
public sealed class ChangeService(IEnumerable<IChangeFeed> feeds, ExplanationEngine explanations)
{
    private readonly IReadOnlyList<IChangeFeed> _feeds = feeds.Where(f => f.ReportsChanges).ToList();

    public bool HasSources => _feeds.Count > 0;

    public IReadOnlyList<string> SourceNames => _feeds.Select(s => s.Name).ToList();

    public Task<ChangeList> GetAsync(ChangeQuery query, CancellationToken cancellationToken) => GetAsync(_feeds, query, cancellationToken);

    /// <summary>Only deployments and rollouts, from the feeds that report them (to mark on charts).</summary>
    public async Task<ChangeList> DeploymentsAsync(ChangeQuery query, CancellationToken cancellationToken)
    {
        var list = await GetAsync(_feeds.Where(s => s.ReportsDeployments), query, cancellationToken);
        return list with { Changes = list.Changes.Where(c => c.Kind == ChangeKind.Deployment).ToList() };
    }

    private async Task<ChangeList> GetAsync(IEnumerable<IChangeFeed> feeds, ChangeQuery query, CancellationToken cancellationToken)
    {
        var (events, blindSpots) = await ReadAsync(feeds, explanations, query.Environments, query.From, query.To, cancellationToken);
        return new ChangeList(TimelineRules.Merge(events).OrderByDescending(c => c.At).ToList(), blindSpots);
    }

    /// <summary>Asks every feed about every environment at once; events outside the range are left out.</summary>
    internal static async Task<(IReadOnlyList<ChangeEvent> Events, IReadOnlyList<BlindSpot> BlindSpots)> ReadAsync(IEnumerable<IChangeFeed> feeds, ExplanationEngine explanations,
        IReadOnlyList<EnvironmentDefinition> environments, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(feeds.SelectMany(feed => environments.Select(async env =>
        {
            try
            {
                var result = await feed.ListChangesAsync(env, from, to, cancellationToken);
                return (Events: result.Value.Select(e => e with { EnvironmentName = env.Name }).ToList(), result.BlindSpots);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var why = explanations.Explain(ex, $"Reading {feed.Name}");
                return (Events: new List<ChangeEvent>(), BlindSpots: (IReadOnlyList<BlindSpot>)[new BlindSpot(feed.Name, $"{env.Name} changes", why.Summary, why)]);
            }
        })));
        return (results.SelectMany(r => r.Events).Where(e => e.At >= from && e.At <= to).ToList(), results.SelectMany(r => r.BlindSpots).ToList());
    }

    /// <summary>What changed in the hours before a problem was first seen ("What changed?" on a finding).</summary>
    public Task<ChangeList> BeforeAsync(DateTimeOffset firstSeen, TimeSpan lookBack, IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken) =>
        GetAsync(new ChangeQuery(environments, firstSeen - lookBack, firstSeen), cancellationToken);
}
