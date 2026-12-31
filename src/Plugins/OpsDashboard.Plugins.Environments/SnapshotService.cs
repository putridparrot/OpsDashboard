using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Snapshots;

namespace OpsDashboard.Plugins.Environments;

/// <summary>Takes snapshots of environments (resources and daily cost) and compares them.</summary>
public sealed class SnapshotService(
    ResourceInventoryService inventory,
    IEnumerable<IResourceInventoryProvider> inventories,
    IEnumerable<ICostProvider> costs,
    SnapshotStore store,
    SettingsService settings,
    ExplanationEngine explanations,
    TimeProvider time)
{
    private const int MaxResources = 20_000;

    /// <summary>Cost is read this far back, or from the start of the month if that's earlier.</summary>
    private const int CostDays = 30;
    private readonly IReadOnlyList<IResourceInventoryProvider> _inventories = inventories.ToList();
    private readonly IReadOnlyList<ICostProvider> _costs = costs.ToList();
    private readonly SemaphoreSlim _taking = new(1, 1);

    public EnvironmentsSettings Options => settings.Plugin<EnvironmentsSettings>(EnvironmentsPlugin.PluginId);

    /// <summary>A plugin lists resources for one of its scopes.</summary>
    public bool Covers(EnvironmentDefinition environment) => _inventories.Any(p => environment.ScopesFor(p.Provider).Count > 0);

    public DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    public IReadOnlyList<SnapshotSummary> List(EnvironmentDefinition environment) => store.List(environment.Id);

    public Snapshot? Get(Guid id) => store.Get(id);

    /// <summary>The read-only commands behind a snapshot.</summary>
    public IReadOnlyList<string> Commands(EnvironmentDefinition environment) =>
        _inventories.Where(p => environment.ScopesFor(p.Provider).Count > 0)
            .Select(p => p.DescribeCommand(environment.ScopesFor(p.Provider), new ResourceQuery { IncludeDetails = true })).ToList();

    /// <summary>
    /// Reads the environment and keeps the result. Without any resources read there's nothing to compare, so that fails;
    /// cost that couldn't be read is a blind spot.
    /// </summary>
    public async Task<Snapshot> TakeAsync(EnvironmentDefinition environment, CancellationToken cancellationToken)
    {
        await _taking.WaitAsync(cancellationToken);
        try
        {
            var takenAt = time.GetUtcNow();
            var options = Options;
            var resources = inventory.SearchAsync([environment], new ResourceQuery(MaxResults: MaxResources) { IncludeDetails = true }, cancellationToken);
            var cost = options.IncludeCost ? CostAsync(environment, cancellationToken) : Task.FromResult<(IReadOnlyList<CostLine>, IReadOnlyList<BlindSpot>)>(([], []));
            await Task.WhenAll(resources, cost);

            var (found, (lines, costProblems)) = (await resources, await cost);
            var blindSpots = found.BlindSpots.ToList();
            if (found.Truncated)
                blindSpots.Add(new BlindSpot("Resources", $"some of {environment.Name}'s resources", $"Only the first {MaxResources:N0} are read."));
            var snapshot = new Snapshot
            {
                EnvironmentId = environment.Id,
                EnvironmentName = environment.Name,
                TakenAt = takenAt,
                Scopes = environment.Scopes.Where(s => _inventories.Any(p => p.Provider.Equals(s.Provider, StringComparison.OrdinalIgnoreCase))).Select(s => $"{s.Provider}:{s.Id}").Order(StringComparer.OrdinalIgnoreCase).ToList(),
                Resources = found.Resources.Select(SnapshotResource.From).ToList(),
                Complete = found.BlindSpots.Count == 0 && !found.Truncated,
                Costs = lines,
                BlindSpots = blindSpots,
                CostBlindSpots = costProblems,
            };

            var previous = store.List(environment.Id).FirstOrDefault() is { } last ? store.Get(last.Id) : null;
            store.Add(snapshot, new SnapshotSummary
            {
                Id = snapshot.Id,
                EnvironmentId = environment.Id,
                EnvironmentName = environment.Name,
                TakenAt = takenAt,
                Resources = snapshot.Resources.Count,
                Complete = snapshot.Complete,
                MonthToDate = CostAnalyzer.MonthToDate(lines, Today),
                Changes = previous is null ? null : SnapshotDiff.Compare(previous, snapshot, options.IgnoreTypes).Counts(previous.TakenAt),
            });
            return snapshot;
        }
        finally
        {
            _taking.Release();
        }
    }

    /// <summary>
    /// The snapshot to compare one with: the newest taken at least <paramref name="age"/> before it, or the oldest there is.
    /// Null when it's the first.
    /// </summary>
    public static SnapshotSummary? Baseline(IReadOnlyList<SnapshotSummary> newestFirst, DateTimeOffset takenAt, TimeSpan age)
    {
        var earlier = newestFirst.Where(s => s.TakenAt < takenAt).ToList();
        // A little slack: a check every 12 hours never runs at exactly the same minute.
        return earlier.FirstOrDefault(s => takenAt - s.TakenAt >= age - TimeSpan.FromMinutes(30)) ?? earlier.LastOrDefault();
    }

    public IReadOnlyList<CostAlert> CostAlerts(Snapshot snapshot)
    {
        var options = Options;
        // As of when it was taken: an old snapshot has no cost for the days since.
        return CostAnalyzer.Analyze(snapshot.Costs, DateOnly.FromDateTime(snapshot.TakenAt.UtcDateTime), options.SpikePercent, options.SpikeAmount);
    }

    public SnapshotDiff Compare(Snapshot before, Snapshot after) => SnapshotDiff.Compare(before, after, Options.IgnoreTypes);

    private async Task<(IReadOnlyList<CostLine>, IReadOnlyList<BlindSpot>)> CostAsync(EnvironmentDefinition environment, CancellationToken cancellationToken)
    {
        // No cloud here reports cost, or it's switched off: nothing the app fails to see.
        var providers = _costs.Where(p => environment.ScopesFor(p.Provider).Count > 0).ToList();
        if (providers.Count == 0)
            return ([], []);

        var today = Today;
        var from = today.AddDays(-CostDays) is var back && back < new DateOnly(today.Year, today.Month, 1) ? back : new DateOnly(today.Year, today.Month, 1);
        var gathered = await ProviderFanOut.ListAsync(
            [environment], providers, p => p.Provider, p => p.SourceName, "cost",
            (p, scopes, ct) => p.GetDailyAsync(scopes, from, today, ct), (line, _) => line, explanations, cancellationToken);
        return (gathered.Items, gathered.BlindSpots);
    }
}
