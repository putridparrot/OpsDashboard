using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Changes;

public enum ChangeKind
{
    Other = 0,

    /// <summary>A new version of an app (a release, a deployment slot swap).</summary>
    Deployment,

    /// <summary>A Kubernetes rollout or Helm upgrade.</summary>
    Rollout,

    /// <summary>A cloud resource created, deleted or reconfigured.</summary>
    Infrastructure,

    /// <summary>A setting, feature flag or secret added or updated (never its value).</summary>
    Configuration,

    /// <summary>A provider incident, maintenance or advisory.</summary>
    ProviderEvent,
}

/// <summary>Something that changed, which may explain a problem that started after it.</summary>
public sealed record ChangeEvent(DateTimeOffset At, string Title, ChangeKind Kind, string Source)
{
    public string? Detail { get; init; }

    /// <summary>Who made it, when known.</summary>
    public string? Actor { get; init; }

    public string? Provider { get; init; }

    public string? EnvironmentName { get; init; }

    public string? ResourceId { get; init; }

    /// <summary>External link, e.g. the provider's portal or a pipeline run.</summary>
    public string? Url { get; init; }

    /// <summary>In-app link to see more.</summary>
    public string? Href { get; init; }
}

/// <summary>Changes in these environments, in this time range.</summary>
public sealed record ChangeQuery(IReadOnlyList<EnvironmentDefinition> Environments, DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// Implemented by plugins that know about changes (resource changes, deployments, rollouts, configuration). The
/// Timeline, "What changed?" on findings and Investigate show these. Read-only.
/// </summary>
public interface IChangeSource
{
    string Name { get; }

    /// <summary>It reports deployments or rollouts, so charts ask it for markers; the others aren't asked.</summary>
    bool ReportsDeployments => false;

    Task<ProviderResult<IReadOnlyList<ChangeEvent>>> GetChangesAsync(ChangeQuery query, CancellationToken cancellationToken);
}

public sealed record ChangeList(IReadOnlyList<ChangeEvent> Changes, IReadOnlyList<BlindSpot> BlindSpots);

/// <summary>Asks every change source at once; a source that fails becomes a blind spot rather than failing the rest.</summary>
public sealed class ChangeService(IEnumerable<IChangeSource> sources, ExplanationEngine explanations)
{
    private readonly IReadOnlyList<IChangeSource> _sources = sources.ToList();

    public bool HasSources => _sources.Count > 0;

    public IReadOnlyList<string> SourceNames => _sources.Select(s => s.Name).ToList();

    public Task<ChangeList> GetAsync(ChangeQuery query, CancellationToken cancellationToken) => GetAsync(_sources, query, cancellationToken);

    /// <summary>Only deployments and rollouts, from the sources that report them (to mark on charts).</summary>
    public async Task<ChangeList> DeploymentsAsync(ChangeQuery query, CancellationToken cancellationToken)
    {
        var list = await GetAsync(_sources.Where(s => s.ReportsDeployments), query, cancellationToken);
        return list with { Changes = list.Changes.Where(c => c.Kind is ChangeKind.Deployment or ChangeKind.Rollout).ToList() };
    }

    private async Task<ChangeList> GetAsync(IEnumerable<IChangeSource> sources, ChangeQuery query, CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(sources.Select
(async source =>
        {
            try
            {
                var result = await source.GetChangesAsync(query, cancellationToken);
                return (result.Value, result.BlindSpots);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var why = explanations.Explain(ex, $"Reading {source.Name}");
                return ((IReadOnlyList<ChangeEvent>)[], (IReadOnlyList<BlindSpot>)[new BlindSpot(source.Name, "changes", why.Summary, why)]);
            }
        }));

        var changes = results.SelectMany(r => r.Item1)
            .Where(c => c.At >= query.From && c.At <= query.To)
            .OrderByDescending(c => c.At)
            .ToList();
        return new ChangeList(changes, results.SelectMany(r => r.Item2).ToList());
    }

    /// <summary>What changed in the hours before a problem was first seen ("What changed?" on a finding).</summary>
    public Task<ChangeList> BeforeAsync(DateTimeOffset firstSeen, TimeSpan lookBack, IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken) =>
        GetAsync(new ChangeQuery(environments, firstSeen - lookBack, firstSeen), cancellationToken);
}
