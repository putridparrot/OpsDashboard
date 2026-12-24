using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Investigation;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Releases;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Telemetry;

/// <summary>
/// Application telemetry for one environment, from every telemetry provider that covers its scopes. A provider that
/// fails becomes a blind spot rather than failing the rest. Also keeps the team's local decisions: issue states,
/// saved investigations and the services seen before.
/// </summary>
public sealed class TelemetryService(
    IEnumerable<ITelemetryProvider> providers,
    ChangeService changes,
    IEnumerable<IInvestigationContributor> contributors,
    ServiceCatalogService catalog,
    DocumentStore documents,
    ExplanationEngine explanations,
    TimeProvider time)
{
    private const string IssueStates = "telemetry.issue-states";
    private const string Investigations = "telemetry.investigations";
    private const string KnownServiceNames = "telemetry.known-services";

    /// <summary>How far before an operation to look for changes.</summary>
    public static readonly TimeSpan ChangeLookBack = TimeSpan.FromHours(6);

    private readonly IReadOnlyList<ITelemetryProvider> _providers = providers.ToList();
    private readonly IReadOnlyList<IInvestigationContributor> _contributors = contributors.ToList();

    public bool HasProviders => _providers.Count > 0;

    /// <summary>A telemetry provider covers at least one of the environment's scopes.</summary>
    public bool Covers(EnvironmentDefinition environment) => _providers.Any(p => environment.ScopesFor(p.Provider).Count > 0);

    public string SourceNames(EnvironmentDefinition environment) =>
        string.Join(", ", _providers.Where(p => environment.ScopesFor(p.Provider).Count > 0).Select(p => p.SourceName).Distinct());

    // ---- Issues ----

    public async Task<ProviderResult<IReadOnlyList<IssueSummary>>> GetIssuesAsync(EnvironmentDefinition environment, CancellationToken cancellationToken)
    {
        var all = await FanOut(environment, "exceptions", (p, s) => p.GetIssuesAsync(s, cancellationToken), cancellationToken);
        var merged = all.Values.SelectMany(v => v)
            .GroupBy(i => i.ProblemId)
            .Select(g => IssueRules.Merge(g.ToList()))
            .OrderByDescending(i => i.Last24h).ThenByDescending(i => i.Total)
            .ToList();
        return all.Result<IReadOnlyList<IssueSummary>>(merged);
    }

    public IReadOnlyDictionary<string, IssueState> GetIssueStates(EnvironmentDefinition environment)
    {
        var prefix = StateKey(environment, "");
        return documents.WithPrefix<IssueState>(IssueStates, prefix).ToDictionary(p => p.Key[prefix.Length..], p => p.Value);
    }

    public IssueState SetResolution(EnvironmentDefinition environment, IssueSummary issue, IssueResolution resolution, string? note = null)
    {
        var state = new IssueState
        {
            Resolution = resolution,
            Changed = time.GetUtcNow(),
            KnownVersions = resolution == IssueResolution.Resolved ? [.. issue.Versions] : [],
            Note = note,
        };
        if (resolution == IssueResolution.Open && note is null)
            documents.Delete(IssueStates, StateKey(environment, issue.ProblemId));
        else
            documents.Set(IssueStates, StateKey(environment, issue.ProblemId), state);
        return state;
    }

    // Problem ids are case-sensitive, so only the environment part is normalised.
    private static string StateKey(EnvironmentDefinition environment, string problemId) => $"{environment.Id:N}|{problemId}";

    // ---- Investigate ----

    public async Task<ProviderResult<IReadOnlyList<OperationMatch>>> FindOperationsAsync(EnvironmentDefinition environment, OperationSearch search, CancellationToken cancellationToken)
    {
        var all = await FanOut(environment, "operations", (p, s) => p.FindOperationsAsync(s, search, cancellationToken), cancellationToken);
        var matches = all.Values.SelectMany(v => v)
            .GroupBy(m => m.OperationId).Select(g => g.First())
            .OrderByDescending(m => m.Failures > 0).ThenByDescending(m => m.Start)
            .ToList();
        return all.Result<IReadOnlyList<OperationMatch>>(matches);
    }

    public async Task<ProviderResult<IReadOnlyList<CallRecord>>> GetCallsAsync(EnvironmentDefinition environment, string operationId, DateTimeOffset? around, CancellationToken cancellationToken)
    {
        var all = await FanOut(environment, "the operation's telemetry", (p, s) => p.GetCallsAsync(s, operationId, around, cancellationToken), cancellationToken);
        return all.Result<IReadOnlyList<CallRecord>>(all.Values.SelectMany(v => v).OrderBy(c => c.Timestamp).ToList());
    }

    /// <summary>The whole investigation of one operation: calls, baselines, spread, changes, other plugins' evidence and the analysis.</summary>
    public async Task<InvestigationReport> InvestigateAsync(EnvironmentDefinition environment, string operationId, DateTimeOffset? around, CancellationToken cancellationToken)
    {
        var calls = await GetCallsAsync(environment, operationId, around, cancellationToken);
        if (calls.Value.Count == 0)
        {
            var (_, _, empty) = CallAnalyzer.Analyze([], new Dictionary<string, CallBaseline>(), null, []);
            return new InvestigationReport
            {
                Environment = environment.Name, OperationId = operationId, Summary = empty, BlindSpots = calls.BlindSpots, Commands = calls.Commands,
            };
        }

        var list = calls.Value;
        var root = CallAnalyzer.FindRootCause(list);
        var baselinesTask = FanOut(environment, "baselines", (p, s) => p.GetBaselinesAsync(s, list, cancellationToken), cancellationToken);
        var spreadTask = root is null
            ? Task.FromResult(new Gathered<BlastRadius?>())
            : FanOut(environment, "how widespread the failure is", (p, s) => p.GetBlastRadiusAsync(s, root, cancellationToken), cancellationToken);
        var changesTask = changes.HasSources
            ? changes.BeforeAsync(list[0].Timestamp, ChangeLookBack, [environment], cancellationToken)
            : Task.FromResult(new ChangeList([], []));
        var evidenceTask = GetEvidenceAsync(environment, list, cancellationToken);
        await Task.WhenAll(baselinesTask, spreadTask, changesTask, evidenceTask);

        var baselines = (await baselinesTask).Values.SelectMany(v => v).GroupBy(b => b.Key).ToDictionary(g => g.Key, g => g.First());
        var spreadParts = await spreadTask;
        var spread = CombineSpread(spreadParts.Values.OfType<BlastRadius>().ToList());
        var changeList = await changesTask;
        var (evidence, evidenceBlindSpots) = await evidenceTask;
        var recentChanges = changeList.Changes.Take(50).ToList();
        var (clues, rootCause, summary) = CallAnalyzer.Analyze(list, baselines, spread, recentChanges, evidence);

        return new InvestigationReport
        {
            Environment = environment.Name,
            OperationId = operationId,
            Calls = list,
            Clues = clues,
            Changes = recentChanges,
            Evidence = evidence,
            Spread = spread,
            RootCause = rootCause,
            Summary = summary,
            BlindSpots = [.. calls.BlindSpots, .. (await baselinesTask).BlindSpots, .. spreadParts.BlindSpots, .. changeList.BlindSpots, .. evidenceBlindSpots],
            Commands = calls.Commands,
        };
    }

    /// <summary>Several telemetry resources saw the same failure: their counts added up.</summary>
    public static BlastRadius? CombineSpread(IReadOnlyList<BlastRadius> parts) => parts.Count switch
    {
        0 => null,
        1 => parts[0],
        _ => new BlastRadius(parts[0].Signature, parts.Sum(p => p.AroundCount), parts.Sum(p => p.AroundOperations), parts.Sum(p => p.AroundUsers),
            parts.Sum(p => p.Total7d), parts.Select(p => p.FirstSeen).Where(f => f is not null).Min()),
    };

    /// <summary>
    /// Evidence from other plugins (e.g. Kubernetes) about the services and instances that handled the operation,
    /// from 15 minutes before it started to 15 minutes after it ended.
    /// </summary>
    private async Task<(IReadOnlyList<InvestigationEvidence>, IReadOnlyList<BlindSpot>)> GetEvidenceAsync(
        EnvironmentDefinition environment, IReadOnlyList<CallRecord> calls, CancellationToken cancellationToken)
    {
        if (calls.Count == 0 || _contributors.Count == 0)
            return ([], []);
        var start = calls[0].Timestamp;
        var end = calls.Max(c => c.Timestamp + c.Duration);
        var scope = new InvestigationScope([environment], start.AddMinutes(-15), end.AddMinutes(15),
            calls.Select(c => c.Role).Where(r => r.Length > 0).Distinct().ToList(),
            calls.Select(c => c.Instance).Where(i => i.Length > 0).Distinct().ToList());
        var blindSpots = new List<BlindSpot>();
        var results = await Task.WhenAll(_contributors.Select(async c =>
        {
            try
            {
                return await c.GetEvidenceAsync(scope, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var why = explanations.Explain(ex, $"Reading {c.Name} evidence");
                lock (blindSpots)
                    blindSpots.Add(new BlindSpot(c.Name, "evidence", why.Summary, why));
                return [];
            }
        }));
        return (results.SelectMany(r => r).ToList(), blindSpots);
    }

    public IReadOnlyList<SavedInvestigation> SavedInvestigations() =>
        documents.All<SavedInvestigation>(Investigations).OrderByDescending(i => i.Created).ToList();

    public SavedInvestigation? GetSaved(Guid id) => documents.Get<SavedInvestigation>(Investigations, id.ToString("N"));

    public void Save(SavedInvestigation investigation) => documents.Set(Investigations, investigation.Id.ToString("N"), investigation);

    public void DeleteSaved(Guid id) => documents.Delete(Investigations, id.ToString("N"));

    // ---- Performance ----

    public async Task<ProviderResult<PerformanceReport>> GetPerformanceAsync(EnvironmentDefinition environment, PerformanceOptions? options, CancellationToken cancellationToken)
    {
        var o = options ?? new PerformanceOptions();
        // Groups below the smaller minimum can't qualify in either window, so leave them out of the result.
        var floor = Math.Max(1, Math.Min(o.MinRecentCalls, o.MinBaselineCalls));
        var all = await FanOut(environment, "request and dependency timings", (p, s) => p.GetPerformanceAsync(s, floor, cancellationToken), cancellationToken);
        var groups = PerformanceRules.Pivot(all.Values.SelectMany(v => v));
        return all.Result(new PerformanceReport(PerformanceRules.Find(groups, o), groups));
    }

    public async Task<ProviderResult<IReadOnlyList<SlowCall>>> GetSlowestAsync(EnvironmentDefinition environment, PerfGroup group, CancellationToken cancellationToken)
    {
        var all = await FanOut(environment, "the slowest calls", (p, s) => p.GetSlowestAsync(s, group, cancellationToken), cancellationToken);
        return all.Result<IReadOnlyList<SlowCall>>(all.Values.SelectMany(v => v).OrderByDescending(c => c.DurationMs).Take(5).ToList());
    }

    public string? TrendQuery(EnvironmentDefinition environment, PerfGroup group) =>
        _providers.Where(p => environment.ScopesFor(p.Provider).Count > 0).Select(p => p.TrendQuery(group)).FirstOrDefault(q => q is not null);

    // ---- Service targets ----

    /// <summary>Services in the catalogue with a target, not hidden.</summary>
    public IReadOnlyList<ServiceInfo> TargetedServices() =>
        catalog.All().Where(s => s.Target is { IsSet: true } && !catalog.IsHidden(s.Name)).ToList();

    public async Task<ProviderResult<IReadOnlyList<SloStatus>>> GetSloAsync(EnvironmentDefinition environment, CancellationToken cancellationToken)
    {
        var services = TargetedServices();
        if (services.Count == 0)
            return new ProviderResult<IReadOnlyList<SloStatus>>([], []);
        var requests = services
            .Select(s => new SloRequest(s.Name, s.Names.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), s.Target!.LatencyMs, s.Target.WindowDays))
            .ToList();
        var all = await FanOut(environment, "request counts for service targets", (p, s) => p.GetSloWindowsAsync(s, requests, cancellationToken), cancellationToken);
        var statuses = services.SelectMany(s =>
        {
            var windows = all.Values
                .Select(v => v.FirstOrDefault(kv => kv.Key.Equals(s.Name, StringComparison.OrdinalIgnoreCase)).Value)
                .OfType<SloWindows>()
                .Aggregate(SloWindows.Zero, (a, b) => a + b);
            return SloRules.Judge(s.Name, environment.Name, s.Target!, windows);
        }).ToList();
        return all.Result<IReadOnlyList<SloStatus>>(statuses);
    }

    // ---- Stray telemetry ----

    public async Task<ProviderResult<TelemetryInventory>> GetRecentServicesAsync(EnvironmentDefinition environment, TimeSpan window, CancellationToken cancellationToken)
    {
        var all = await FanOut(environment, "which services report", (p, s) => p.GetRecentServicesAsync(s, window, cancellationToken), cancellationToken);
        return all.Result(new TelemetryInventory(all.Values.SelectMany(v => v.Roles).ToList(), all.Values.SelectMany(v => v.Local).ToList()));
    }

    /// <summary>Service names seen reporting to this environment before; null before the first check.</summary>
    public IReadOnlySet<string>? KnownServices(EnvironmentDefinition environment) =>
        documents.Get<List<string>>(KnownServiceNames, environment.Id.ToString("N"))?.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public void RememberServices(EnvironmentDefinition environment, IEnumerable<string> names)
    {
        var known = documents.Get<List<string>>(KnownServiceNames, environment.Id.ToString("N")) ?? [];
        documents.Set(KnownServiceNames, environment.Id.ToString("N"), known.Union(names, StringComparer.OrdinalIgnoreCase).Order().ToList());
    }

    // ---- Releases ----

    public async Task<ProviderResult<IReadOnlyList<VersionObservation>>> GetVersionsAsync(EnvironmentDefinition environment, TimeSpan lookback, CancellationToken cancellationToken)
    {
        var all = await FanOut(environment, "which versions run", (p, s) => p.GetVersionsAsync(s, lookback, cancellationToken), cancellationToken);
        return all.Result<IReadOnlyList<VersionObservation>>(all.Values.SelectMany(v => v).ToList());
    }

    public async Task<ProviderResult<ReleaseMeasurement>> GetReleaseMeasurementAsync(EnvironmentDefinition environment, ReleaseWindow window, CancellationToken cancellationToken)
    {
        var all = await FanOut(environment, "health before and after a release", (p, s) => p.GetReleaseMeasurementAsync(s, window, cancellationToken), cancellationToken);
        return all.Result(new ReleaseMeasurement(
            all.Values.SelectMany(v => v.Phases).ToList(), all.Values.SelectMany(v => v.Exceptions).ToList(), all.Values.SelectMany(v => v.Dependencies).ToList()));
    }

    // ---- Plumbing ----

    private sealed class Gathered<T>
    {
        public List<T> Values { get; } = [];
        public List<BlindSpot> BlindSpots { get; } = [];
        public List<string> Commands { get; } = [];
        public bool Truncated { get; set; }

        public ProviderResult<TResult> Result<TResult>(TResult value) =>
            new(value, BlindSpots) { Commands = Commands, Truncated = Truncated };
    }

    /// <summary>Asks every provider that covers the environment; a failing one becomes a blind spot.</summary>
    private async Task<Gathered<T>> FanOut<T>(
        EnvironmentDefinition environment, string what,
        Func<ITelemetryProvider, IReadOnlyList<CloudScope>, Task<ProviderResult<T>>> call,
        CancellationToken cancellationToken)
    {
        var gathered = new Gathered<T>();
        var covering = _providers.Select(p => (Provider: p, Scopes: environment.ScopesFor(p.Provider))).Where(x => x.Scopes.Count > 0).ToList();
        if (covering.Count == 0)
        {
            gathered.BlindSpots.Add(new BlindSpot("Telemetry", what,
                _providers.Count == 0
                    ? "No plugin that reads application telemetry is enabled."
                    : $"None of {environment.Name}'s scopes belong to a provider that reads application telemetry."));
            return gathered;
        }

        var results = await Task.WhenAll(covering.Select(async x =>
        {
            try
            {
                return (x.Provider, Result: (ProviderResult<T>?)await call(x.Provider, x.Scopes), Error: (Exception?)null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return (x.Provider, Result: (ProviderResult<T>?)null, Error: ex);
            }
        }));

        foreach (var (provider, result, error) in results)
        {
            if (result is not null)
            {
                gathered.Values.Add(result.Value);
                gathered.BlindSpots.AddRange(result.BlindSpots);
                gathered.Commands.AddRange(result.Commands);
                gathered.Truncated |= result.Truncated;
            }
            else if (error is not null)
            {
                var why = explanations.Explain(error, $"Reading {what} from {provider.SourceName}", provider.Provider);
                gathered.BlindSpots.Add(new BlindSpot(provider.SourceName, what, why.Summary, why));
            }
        }
        return gathered;
    }
}
