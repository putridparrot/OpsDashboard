using OpsDashboard.Core.Data;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Signals;

namespace OpsDashboard.Plugins.Data;

/// <summary>Raises a finding for each search indexer that is broken, whose last run failed, or that couldn't index some items.</summary>
public sealed class IndexerCheck(SearchService search) : IMonitorTask
{
    public string Id => "data.indexers";

    public string Name => "Search indexers";

    public string Description => "Checks every indexer in your environments' search services: failed runs, items that failed to index, and indexers in error.";

    public TimeSpan Interval => TimeSpan.FromMinutes(30);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var services = await search.GetAsync(context.Environments, indexersOnly: true, cancellationToken);
        return new MonitorResult(services.Items.SelectMany(Findings).ToList(), services.BlindSpots);
    }

    public static IEnumerable<FindingReport> Findings(SearchServiceView view)
    {
        var service = view.Service;
        foreach (var indexer in view.Indexers)
        {
            if (SearchRules.Evaluate(indexer) is not { } problem)
                continue;
            yield return new FindingReport($"indexer|{service.Id}|{indexer.Name}".ToLowerInvariant(), problem.Severity, $"{service.Name}: {problem.Title}", SearchRules.IndexerText(indexer, service))
            {
                Provider = service.Provider, ResourceId = service.Id, EnvironmentName = service.EnvironmentName,
            };
        }
    }
}

/// <summary>Runs the saved searches that have an alert.</summary>
public sealed class SavedSearchCheck(SearchService search) : IMonitorTask
{
    public string Id => "data.searches";

    public string Name => "Saved searches";

    public string Description => "Runs the saved searches that have an alert and raises a finding when it fires: too many or too few documents, or the newest one is too old.";

    public TimeSpan Interval => TimeSpan.FromMinutes(30);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var results = await search.CheckAsync(context.Environments, cancellationToken);
        return new MonitorResult(
            results.Where(r => r.Fired).Select(r => new FindingReport($"search|{r.Query.Id}", r.Query.Alert!.Severity, $"{r.Query.Name}: {r.Reason}",
                $"The search of {r.Query.Service}/{r.Query.Index}{(string.IsNullOrWhiteSpace(r.Query.Filter) || r.Query.Json is not null ? "" : $" with filter {r.Query.Filter}")}.") { EnvironmentName = r.Query.Environment }).ToList(),
            results.Where(r => r.Problem is not null).Select(r => new BlindSpot("Saved searches", $"'{r.Query.Name}' in {r.Query.Environment}", r.Reason, r.Problem)).ToList());
    }
}

/// <summary>Raises a finding for each watched folder that hasn't received a new file in time.</summary>
public sealed class FolderWatchCheck(BlobService blobs, TimeProvider time) : IMonitorTask
{
    public string Id => "data.folders";

    public string Name => "Watched folders";

    public string Description => "Looks for the newest file in each folder you watch (Files page), and raises a finding when none arrived in time: the job that writes it has probably stopped.";

    public TimeSpan Interval => TimeSpan.FromMinutes(30);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var results = await blobs.CheckAsync(context.Environments, cancellationToken);
        return new MonitorResult(Findings(results, time.GetUtcNow()).ToList(), BlindSpots(results));
    }

    public static IEnumerable<FindingReport> Findings(IEnumerable<BlobWatchResult> results, DateTimeOffset now)
    {
        foreach (var result in results)
        {
            if (BlobRules.Evaluate(result, now) is { } problem)
                yield return new FindingReport($"folder|{result.Watch.Id}", problem.Severity, problem.Title, problem.Detail) { EnvironmentName = result.Watch.Environment };
        }
    }

    internal static IReadOnlyList<BlindSpot> BlindSpots(IEnumerable<BlobWatchResult> results) =>
        results.Where(r => r.Problem is not null).Select(r => new BlindSpot("Watched folders", $"'{r.Watch.Name}' in {r.Watch.Environment}", r.Problem!.Summary, r.Problem)).ToList();
}

/// <summary>Search index sizes, and how long since each watched folder got a new file, for Signals.</summary>
public sealed class DataSignals(SearchService search, BlobService blobs, TimeProvider time) : ISignalSource
{
    public const string Documents = "search.documents";
    public const string Storage = "search.storage";
    public const string NewestAge = "blob.newest-age";

    public string Name => "Search and files";

    public IReadOnlyList<SignalMetric> Metrics { get; } =
    [
        new(Documents, "Documents in a search index", "documents")
        {
            Description = "Per index. Subjects are service/index.",
            Suggestions =
            [
                new("Index lost documents", SignalCondition.DecreasedByPercent, 10)
                {
                    Description = "Down by more than 10% in a day: an index was rebuilt, reset or cleared.", WindowHours = 24, Severity = Severity.Error,
                },
                new("Index stopped growing", SignalCondition.Unchanged)
                {
                    Description = "No change in a day: the indexer or feed may have stopped. Narrow it to indexes that should keep receiving data.", WindowHours = 24, Subject = "my-service/my-index",
                },
                new("Index empty", SignalCondition.Below, 1) { Description = "No documents at all.", Severity = Severity.Error },
            ],
        },
        new(Storage, "Search service storage", "MB")
        {
            Description = "Per service, with its storage quota as the limit.",
            Suggestions =
            [
                new("Search storage nearly full", SignalCondition.PercentOfLimitAbove, 80)
                {
                    Description = "Over 80% of the service's storage quota: indexing fails when it's full. Add partitions or move to a higher tier.", Severity = Severity.Error,
                },
                new("Search storage full within 2 weeks", SignalCondition.ReachesLimitWithin, 14)
                {
                    Description = "At the rate it grew over the last week, storage runs out within 14 days.", WindowHours = 168,
                },
            ],
        },
        new(NewestAge, "Time since the newest file in a watched folder", "hours")
        {
            Description = "Per watched folder, with its allowed age as the limit.",
            Suggestions =
            [
                new("Watched folder getting late", SignalCondition.PercentOfLimitAbove, 75)
                {
                    Description = "Three quarters of the allowed time gone without a new file: an early warning. The Watched folders check already reports one that's overdue.", Severity = Severity.Info,
                },
            ],
        },
    ];

    public async Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var services = search.GetAsync(environments, indexersOnly: false, cancellationToken);
        var folders = blobs.CheckAsync(environments, cancellationToken);
        await Task.WhenAll(services, folders);
        var now = time.GetUtcNow();
        return new ProviderResult<IReadOnlyList<SignalSample>>(
            [.. (await services).Items.SelectMany(Samples), .. (await folders).Select(f => Sample(f, now)).OfType<SignalSample>()],
            [.. (await services).BlindSpots, .. FolderWatchCheck.BlindSpots(await folders)]);
    }

    public static IEnumerable<SignalSample> Samples(SearchServiceView view)
    {
        var (service, href) = (view.Service, $"search?env={Uri.EscapeDataString(view.Service.EnvironmentName)}&q={Uri.EscapeDataString(view.Service.Name)}");
        foreach (var index in view.Indexes)
            yield return new SignalSample(Documents, $"{service.Name}/{index.Name}", index.Documents) { EnvironmentName = service.EnvironmentName, Provider = service.Provider, ResourceId = service.Id, Href = href };
        if (view.Storage is { } storage)
        {
            yield return new SignalSample(Storage, service.Name, Megabytes(storage.UsedBytes))
            {
                Limit = storage.QuotaBytes is { } quota ? Megabytes(quota) : null, EnvironmentName = service.EnvironmentName, Provider = service.Provider, ResourceId = service.Id, Href = href,
            };
        }
    }

    public static SignalSample? Sample(BlobWatchResult result, DateTimeOffset now) => result.Age(now) is { } age
        ? new SignalSample(NewestAge, result.Watch.Name, Math.Round(age.TotalHours, 2)) { Limit = result.Watch.MaxAgeHours, EnvironmentName = result.Watch.Environment, Href = "blobs" }
        : null;

    private static double Megabytes(long bytes) => Math.Round(bytes / (1024.0 * 1024.0), 2);
}

/// <summary>The digest's search and files section: indexer problems, saved searches that fire, and overdue folders.</summary>
public sealed class DataDigest(SearchService search, BlobService blobs, TimeProvider time) : IDigestContributor
{
    public int Order => 55;

    public async Task<DigestSection?> GetSectionAsync(DigestScope scope, CancellationToken cancellationToken)
    {
        var services = await search.GetAsync(scope.Environments, indexersOnly: true, cancellationToken);
        var searches = await search.CheckAsync(scope.Environments, cancellationToken);
        var folders = await blobs.CheckAsync(scope.Environments, cancellationToken);
        return Section(services.Items, searches, folders, time.GetUtcNow());
    }

    /// <summary>Null when there's nothing to watch.</summary>
    public static DigestSection? Section(IReadOnlyList<SearchServiceView> services, IReadOnlyList<SavedSearchResult> searches, IReadOnlyList<BlobWatchResult> folders, DateTimeOffset now)
    {
        if (services.Count + searches.Count + folders.Count == 0)
            return null;
        var items = services.SelectMany(IndexerCheck.Findings).Select(f => new DigestItem(f.Severity, f.Title) { Href = "search", EnvironmentName = f.EnvironmentName })
            .Concat(searches.Where(s => s.Fired).Select(s => new DigestItem(s.Query.Alert!.Severity, $"{s.Query.Name}: {s.Reason}") { Href = $"search?id={s.Query.Id}", EnvironmentName = s.Query.Environment }))
            .Concat(FolderWatchCheck.Findings(folders, now).Select(f => new DigestItem(f.Severity, f.Title) { Detail = f.Detail, Href = "blobs", EnvironmentName = f.EnvironmentName }))
            .OrderByDescending(i => i.Severity).ToList();
        var unread = searches.Count(s => s.Problem is not null) + folders.Count(f => f.Problem is not null);
        return new DigestSection("Search and files", "DatabaseSearch")
        {
            Summary = (items.Count == 0 ? $"{Count(services.Sum(s => s.Indexers.Count), "indexer")} and {Count(folders.Count, "watched folder")}, no problems found" : Count(items.Count, "problem"))
                + (unread > 0 ? $"; {unread} couldn't be checked" : ""),
            NeedsAttention = items.Any(i => i.Severity >= Severity.Error),
            Href = "search",
            Items = items.Take(12).ToList(),
        };
    }

    private static string Count(int n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";
}
