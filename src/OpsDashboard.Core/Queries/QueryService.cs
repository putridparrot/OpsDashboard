using System.Collections.Concurrent;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Core.Queries;

/// <summary>Runs saved and ad-hoc queries through the provider plugins, and keeps each saved query's latest run.</summary>
public sealed class QueryService(IEnumerable<IQueryRunner> providers, SettingsService settings, ExplanationEngine explanations, TimeProvider time)
{
    private readonly IReadOnlyList<IQueryRunner> _providers = providers.ToList();
    private readonly ConcurrentDictionary<Guid, QueryRun> _latest = new();

    public event Action<Guid>? Ran;

    public IReadOnlyList<QueryKind> Kinds => _providers.SelectMany(p => p.Kinds).ToList();

    public IReadOnlyList<SavedQuery> Saved => settings.Current.Queries;

    public SavedQuery? Find(Guid id) => settings.Current.Queries.FirstOrDefault(q => q.Id == id);

    public QueryRun? Latest(Guid id) => _latest.GetValueOrDefault(id);

    /// <summary>Adds or replaces a query in the library.</summary>
    public void Save(SavedQuery query) => settings.Update(s =>
    {
        var index = s.Queries.FindIndex(q => q.Id == query.Id);
        if (index >= 0)
            s.Queries[index] = query;
        else
            s.Queries.Add(query);
    });

    public void Delete(Guid id)
    {
        settings.Update(s => s.Queries.RemoveAll(q => q.Id == id));
        _latest.TryRemove(id, out _);
    }

    /// <summary>
    /// Targets in each environment, asked one environment at a time: its own limits (e.g. chosen Application
    /// Insights) apply to it alone, not to the others.
    /// </summary>
    public async Task<IReadOnlyList<QueryTarget>> ListTargetsAsync(string provider, string kind, IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var perEnvironment = await Task.WhenAll(environments
            .Select(e => e.ScopesFor(provider))
            .Where(scopes => scopes.Count > 0)
            .Select(scopes => Provider(provider).ListTargetsAsync(kind, scopes, cancellationToken)));
        return perEnvironment.SelectMany(t => t).DistinctBy(t => t.Id.ToLowerInvariant()).ToList();
    }

    public QueryRequest Request(SavedQuery query)
    {
        var environments = query.EnvironmentId is { } id
            ? settings.Current.Environments.Where(e => e.Id == id).ToList()
            : settings.Current.Environments;
        return new QueryRequest(query.Provider, query.Kind, query.Text, environments.SelectMany(e => e.ScopesFor(query.Provider)).Distinct().ToList())
        {
            TargetId = query.TargetId,
            TimeRangeHours = query.TimeRangeHours,
        };
    }

    public string DescribeCommand(SavedQuery query) => Provider(query.Provider).DescribeCommand(Request(query));

    /// <summary>Runs a query (saved or not) and records the run against its id. Never throws: failures come back explained.</summary>
    public async Task<QueryRun> RunAsync(SavedQuery query, CancellationToken cancellationToken)
    {
        var request = Request(query);
        QueryRun run;
        try
        {
            var provider = Provider(query.Provider);
            var result = await provider.RunAsync(request, cancellationToken);
            run = new QueryRun(query.Id, time.GetUtcNow(), result, null) { Alert = QueryRules.Alert(query, result), Command = provider.DescribeCommand(request) };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            run = new QueryRun(query.Id, time.GetUtcNow(), _latest.GetValueOrDefault(query.Id)?.Result, explanations.Explain(ex, $"Running \"{query.Name}\"", query.Provider))
            {
                Alert = _latest.GetValueOrDefault(query.Id)?.Alert,
            };
        }

        _latest[query.Id] = run;
        Ran?.Invoke(query.Id);
        return run;
    }

    private IQueryRunner Provider(string provider) =>
        _providers.FirstOrDefault(p => string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase))
        ?? throw new ExplainedException(new Explanation("query.no-provider", "No plugin runs this query",
            $"The plugin that runs {provider} queries isn't enabled.", ["Turn it on in Plugins, then restart."]));
}

/// <summary>Background check: runs pinned queries when due, and raises a finding when one's alert condition holds.</summary>
public sealed class PinnedQueriesCheck(QueryService queries, TimeProvider time) : IMonitorTask
{
    private readonly Dictionary<Guid, FindingReport> _alerts = [];

    public string Id => "core.pinned-queries";

    public string Name => "Pinned queries";

    public string Description => "Runs the queries pinned to the Overview on their own schedule, and raises a finding when one's alert condition holds.";

    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var blindSpots = new List<BlindSpot>();
        var pinned = queries.Saved.Where(q => q.Pinned).ToList();
        foreach (var query in pinned.Where(q => QueryRules.IsDue(q, queries.Latest(q.Id), time.GetUtcNow())))
        {
            var run = await queries.RunAsync(query, cancellationToken);
            if (run.Problem is { } problem)
            {
                blindSpots.Add(new BlindSpot(Name, $"query \"{query.Name}\"", problem.Summary, problem));
                continue; // Keep the last known alert state until the query runs again.
            }

            if (run.Alert is { } severity)
            {
                _alerts[query.Id] = new FindingReport(query.Id.ToString(), severity, $"Query \"{query.Name}\": {QueryRules.Measure(run.Result!)}",
                    $"Alert when it returns more than {query.AlertWhenRowsAbove}; it returned {QueryRules.Measure(run.Result!)}.")
                {
                    Provider = query.Provider,
                    Explanation = new Explanation("query.threshold", "Query alert",
                        "One of your pinned queries crossed the limit you set for it.",
                        ["Open the query on the Queries page to see the rows."], run.Command),
                    Evidence = [new EvidenceLink($"Open \"{query.Name}\"", $"queries?id={query.Id}")],
                };
            }
            else
            {
                _alerts.Remove(query.Id);
            }
        }

        // Only queries still pinned keep their findings.
        foreach (var gone in _alerts.Keys.Where(id => pinned.All(q => q.Id != id)).ToList())
            _alerts.Remove(gone);

        return new MonitorResult(_alerts.Values.ToList(), blindSpots);
    }
}
