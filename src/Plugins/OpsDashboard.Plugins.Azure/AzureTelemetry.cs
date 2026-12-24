using System.Collections.Concurrent;
using Azure.Core;
using Azure.Monitor.Query;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Releases;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Application telemetry from every Application Insights resource in the environment's scopes. Runs read-only KQL through
/// the Logs query API; a resource that can't be read becomes a blind spot.
/// </summary>
public sealed class AzureTelemetry(ResourceGraphClient graph, TokenCredential credential, AzureScopeDiscovery discovery, TimeProvider time) : ITelemetryProvider
{
    private const int Parallel = 6;
    private static readonly TimeSpan ComponentCacheFor = TimeSpan.FromMinutes(10);

    private readonly LogsQueryClient _logs = new(credential);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<Component> Components)> _components = new();

    private sealed record Component(string Id, string Name);

    public string Provider => ProviderNames.Azure;

    public string SourceName => AppInsightsTelemetry.SourceName;

    public async Task<ProviderResult<IReadOnlyList<IssueSummary>>> GetIssuesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var run = await RunAsync(scopes, "exceptions", AppInsightsTelemetry.IssuesQuery, AppInsightsTelemetry.IssuesRange, cancellationToken);
        return run.Result<IReadOnlyList<IssueSummary>>(run.Rows.Select(r => AppInsightsTelemetry.ToIssue(r.Row, r.Component.Id)).ToList());
    }

    public async Task<ProviderResult<IReadOnlyList<OperationMatch>>> FindOperationsAsync(IReadOnlyList<CloudScope> scopes, OperationSearch search, CancellationToken cancellationToken)
    {
        var range = AppInsightsTelemetry.RangeEndingAt(search.To - search.From + TimeSpan.FromHours(2), search.To, time.GetUtcNow());
        var run = await RunAsync(scopes, "operations", AppInsightsTelemetry.FindOperationsQuery(search), range, cancellationToken);
        return run.Result<IReadOnlyList<OperationMatch>>(run.Rows.Select(r => AppInsightsTelemetry.ToOperation(r.Row)).ToList());
    }

    public async Task<ProviderResult<IReadOnlyList<CallRecord>>> GetCallsAsync(IReadOnlyList<CloudScope> scopes, string operationId, DateTimeOffset? around, CancellationToken cancellationToken)
    {
        var range = around is null ? TimeSpan.FromDays(30) : AppInsightsTelemetry.RangeEndingAt(TimeSpan.FromDays(2), around.Value.AddDays(1), time.GetUtcNow());
        var run = await RunAsync(scopes, "the operation's telemetry", AppInsightsTelemetry.CallsQuery(operationId, around), range, cancellationToken);
        return run.Result<IReadOnlyList<CallRecord>>(run.Rows.Select(r => AppInsightsTelemetry.ToCall(r.Row)).OrderBy(c => c.Timestamp).ToList());
    }

    public async Task<ProviderResult<IReadOnlyList<CallBaseline>>> GetBaselinesAsync(IReadOnlyList<CloudScope> scopes, IReadOnlyList<CallRecord> calls, CancellationToken cancellationToken)
    {
        if (AppInsightsTelemetry.BaselinesQuery(calls) is not { } kql)
            return new ProviderResult<IReadOnlyList<CallBaseline>>([], []);
        var range = AppInsightsTelemetry.RangeEndingAt(TimeSpan.FromDays(8), calls[0].Timestamp, time.GetUtcNow());
        var run = await RunAsync(scopes, "baselines", kql, range, cancellationToken);
        return run.Result<IReadOnlyList<CallBaseline>>(run.Rows.Select(r => AppInsightsTelemetry.ToBaseline(r.Row)).ToList());
    }

    public async Task<ProviderResult<BlastRadius?>> GetBlastRadiusAsync(IReadOnlyList<CloudScope> scopes, CallRecord rootCause, CancellationToken cancellationToken)
    {
        if (AppInsightsTelemetry.SignatureOf(rootCause) is not { } signature)
            return new ProviderResult<BlastRadius?>(null, []);
        var range = AppInsightsTelemetry.RangeEndingAt(TimeSpan.FromDays(8), rootCause.Timestamp.AddHours(12), time.GetUtcNow());
        var run = await RunAsync(scopes, "how widespread the failure is", AppInsightsTelemetry.BlastRadiusQuery(signature, rootCause.Timestamp), range, cancellationToken);
        var parts = run.Rows.Select(r => AppInsightsTelemetry.ToBlastRadius(signature, r.Row)).OfType<BlastRadius>().ToList();
        return run.Result(TelemetryService.CombineSpread(parts));
    }

    public async Task<ProviderResult<IReadOnlyList<PerfRow>>> GetPerformanceAsync(IReadOnlyList<CloudScope> scopes, long minimumCalls, CancellationToken cancellationToken)
    {
        var dependencies = RunAsync(scopes, "dependency timings", AppInsightsTelemetry.DependencyQuery(minimumCalls), AppInsightsTelemetry.PerformanceRange, cancellationToken);
        var requests = RunAsync(scopes, "request timings", AppInsightsTelemetry.RequestQuery(minimumCalls), AppInsightsTelemetry.PerformanceRange, cancellationToken);
        var (d, r) = (await dependencies, await requests);
        var rows = d.Rows.Select(x => AppInsightsTelemetry.ToPerfRow(x.Row, PerfKind.Dependency, x.Component.Id))
            .Concat(r.Rows.Select(x => AppInsightsTelemetry.ToPerfRow(x.Row, PerfKind.Request, x.Component.Id)))
            .ToList();
        return new ProviderResult<IReadOnlyList<PerfRow>>(rows, [.. d.BlindSpots, .. r.BlindSpots.Where(b => !d.BlindSpots.Contains(b))])
        {
            Commands = [.. d.Commands, .. r.Commands],
        };
    }

    public async Task<ProviderResult<IReadOnlyList<SlowCall>>> GetSlowestAsync(IReadOnlyList<CloudScope> scopes, PerfGroup group, CancellationToken cancellationToken)
    {
        var only = group.ResourceId is { Length: > 0 } id ? id : null;
        var run = await RunAsync(scopes, "the slowest calls", AppInsightsTelemetry.SlowestQuery(group), TimeSpan.FromDays(1.5), cancellationToken, only);
        return run.Result<IReadOnlyList<SlowCall>>(run.Rows.Select(r => AppInsightsTelemetry.ToSlowCall(r.Row)).ToList());
    }

    public async Task<ProviderResult<IReadOnlyDictionary<string, SloWindows>>> GetSloWindowsAsync(IReadOnlyList<CloudScope> scopes, IReadOnlyList<SloRequest> services, CancellationToken cancellationToken)
    {
        if (services.Count == 0)
            return new ProviderResult<IReadOnlyDictionary<string, SloWindows>>(new Dictionary<string, SloWindows>(), []);
        var run = await RunAsync(scopes, "request counts", AppInsightsTelemetry.SloQuery(services), AppInsightsTelemetry.SloRange(services), cancellationToken);
        var windows = run.Rows.Select(r => AppInsightsTelemetry.ToSloWindows(r.Row))
            .GroupBy(x => x.Service, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Windows).Aggregate(SloWindows.Zero, (a, b) => a + b), StringComparer.OrdinalIgnoreCase);
        return run.Result<IReadOnlyDictionary<string, SloWindows>>(windows);
    }

    public async Task<ProviderResult<TelemetryInventory>> GetRecentServicesAsync(IReadOnlyList<CloudScope> scopes, TimeSpan window, CancellationToken cancellationToken)
    {
        var range = window + TimeSpan.FromMinutes(5);
        var roles = RunAsync(scopes, "which services report", AppInsightsTelemetry.RolesQuery(window), range, cancellationToken);
        var local = RunAsync(scopes, "requests on localhost", AppInsightsTelemetry.LocalTrafficQuery(window), range, cancellationToken);
        var (ro, lo) = (await roles, await local);
        return new ProviderResult<TelemetryInventory>(
            new TelemetryInventory(ro.Rows.Select(r => AppInsightsTelemetry.ToRole(r.Row)).ToList(), lo.Rows.Select(r => AppInsightsTelemetry.ToLocal(r.Row)).ToList()),
            [.. ro.BlindSpots, .. lo.BlindSpots.Where(b => !ro.BlindSpots.Contains(b))])
        {
            Commands = [.. ro.Commands, .. lo.Commands],
        };
    }

    public async Task<ProviderResult<IReadOnlyList<VersionObservation>>> GetVersionsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan lookback, CancellationToken cancellationToken)
    {
        var run = await RunAsync(scopes, "which versions run", AppInsightsTelemetry.VersionsQuery(lookback), lookback + TimeSpan.FromHours(1), cancellationToken);
        return run.Result<IReadOnlyList<VersionObservation>>(run.Rows.Select(r => AppInsightsTelemetry.ToVersion(r.Row)).ToList());
    }

    public async Task<ProviderResult<ReleaseMeasurement>> GetReleaseMeasurementAsync(IReadOnlyList<CloudScope> scopes, ReleaseWindow window, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var range = AppInsightsTelemetry.RangeEndingAt(ReleaseWindow.Length * 3, window.End, now);
        var history = AppInsightsTelemetry.RangeEndingAt(ReleaseWindow.ExceptionHistory + ReleaseWindow.Length * 3, window.End, now);
        var health = RunAsync(scopes, "requests either side of the release", AppInsightsTelemetry.ReleaseHealthQuery(window), range, cancellationToken);
        var exceptions = RunAsync(scopes, "exceptions either side of the release", AppInsightsTelemetry.ReleaseExceptionsQuery(window), history, cancellationToken);
        var dependencies = RunAsync(scopes, "outgoing calls either side of the release", AppInsightsTelemetry.ReleaseDependenciesQuery(window), range, cancellationToken);
        var (h, e, d) = (await health, await exceptions, await dependencies);
        return new ProviderResult<ReleaseMeasurement>(
            new ReleaseMeasurement(
                h.Rows.Select(r => AppInsightsTelemetry.ToPhase(r.Row)).ToList(),
                e.Rows.Select(r => AppInsightsTelemetry.ToExceptionRow(r.Row)).ToList(),
                d.Rows.Select(r => AppInsightsTelemetry.ToDependencyRow(r.Row)).ToList()),
            h.BlindSpots.Concat(e.BlindSpots).Concat(d.BlindSpots).DistinctBy(b => (b.What, b.Reason)).ToList())
        {
            Commands = [.. h.Commands.Take(1), .. e.Commands.Take(1), .. d.Commands.Take(1)],
        };
    }

    public string? TrendQuery
(PerfGroup group) => AppInsightsTelemetry.TrendQuery(group);

    // ---- Plumbing ----

    private sealed record Run(List<(Component Component, LogRow Row)> Rows, List<BlindSpot> BlindSpots, List<string> Commands)
    {
        public ProviderResult<T> Result<T>(T value) => new(value, BlindSpots) { Commands = Commands };
    }

    /// <summary>Runs one query against every Application Insights resource in the scopes (or just <paramref name="onlyResourceId"/>).</summary>
    private async Task<Run> RunAsync(IReadOnlyList<CloudScope> scopes, string what, string kql, TimeSpan range, CancellationToken cancellationToken, string? onlyResourceId = null)
    {
        var (components, blindSpots) = await ComponentsAsync(scopes, cancellationToken);
        if (onlyResourceId is not null)
            components = components.Where(c => c.Id.Equals(onlyResourceId, StringComparison.OrdinalIgnoreCase)).DefaultIfEmpty(new Component(onlyResourceId, onlyResourceId)).ToList();

        var rows = new List<(Component, LogRow)>();
        var commands = components.Take(3).Select(c => AzureServiceMap.Command(c.Id, kql, range)).ToList();
        using var gate = new SemaphoreSlim(Parallel);
        await Task.WhenAll(components.Select(async component =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var result = await LogsAsync(component.Id, kql, range, cancellationToken);
                lock (rows)
                    rows.AddRange(result.Select(r => (component, r)));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lock (blindSpots)
                    blindSpots.Add(new BlindSpot(SourceName, $"{component.Name}: {what}", $"Couldn't query its telemetry: {ex.Message.Split('\n')[0]}"));
            }
            finally
            {
                gate.Release();
            }
        }));
        return new Run(rows, blindSpots, commands);
    }

    private async Task<(IReadOnlyList<Component>, List<BlindSpot>)> ComponentsAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        if (reachable.Count == 0)
            return ([], blindSpots);

        var key = string.Join('|', reachable.Select(s => s.Id).Order(StringComparer.OrdinalIgnoreCase));
        if (!_components.TryGetValue(key, out var cached) || time.GetUtcNow() - cached.At > ComponentCacheFor)
        {
            var subscriptions = ResourceGraph.SubscriptionIds(reachable);
            var (pages, _, _) = await graph.QueryAsync($"""
                Resources
                | where type =~ 'microsoft.insights/components'
                | where {ResourceGraph.ScopeFilter(reachable)}
                | project id, name
                """, subscriptions, 1000, cancellationToken);
            var (columns, values) = QueryTables.FromObjectRows(pages, 1000);
            var idIndex = columns.IndexOf("id");
            var nameIndex = columns.IndexOf("name");
            var components = values
                .Where(v => idIndex >= 0 && v[idIndex] is { Length: > 0 })
                .Select(v => new Component(v[idIndex]!, nameIndex >= 0 ? v[nameIndex] ?? v[idIndex]! : v[idIndex]!))
                .ToList();
            cached = (time.GetUtcNow(), components);
            _components[key] = cached;
        }

        if (cached.Components.Count == 0)
        {
            var subscriptions = ResourceGraph.SubscriptionIds(reachable);
            blindSpots.Add(new BlindSpot(SourceName, "application telemetry", "No Application Insights resources in these scopes, so there's no telemetry to read.",
                new Explanation("telemetry.no-app-insights", "No Application Insights",
                    "Issues, Investigate and Slowdowns read Application Insights request, dependency and exception telemetry, and none of the environment's subscriptions or resource groups has an Application Insights resource.",
                    ["Add the subscription or resource group that holds your Application Insights resources to the environment.", "Instrument the services with Application Insights or OpenTelemetry (Azure Monitor exporter)."],
                    $"az graph query -q \"Resources | where type =~ 'microsoft.insights/components' | project name, resourceGroup\" --subscriptions {string.Join(' ', subscriptions)}")));
        }
        return (cached.Components, blindSpots);
    }

    private async Task<IReadOnlyList<LogRow>> LogsAsync(string resourceId, string kql, TimeSpan range, CancellationToken cancellationToken)
    {
        var response = await _logs.QueryResourceAsync(new ResourceIdentifier(resourceId), kql, new QueryTimeRange(range), cancellationToken: cancellationToken);
        var table = response.Value.Table;
        var columns = table.Columns.Select(c => c.Name).ToList();
        return table.Rows
            .Select(row => new LogRow(Enumerable.Range(0, columns.Count).ToDictionary(i => columns[i], i => (object?)row[i])))
            .ToList();
    }
}
