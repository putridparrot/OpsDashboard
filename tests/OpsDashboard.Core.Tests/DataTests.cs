using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpsDashboard.Core.Data;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Data;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public class SearchRulesTests
{
    private static readonly SearchServiceInfo Service = new("fake", "/s/srch", "srch-dev", "srch-dev.search.windows.net") { EnvironmentName = "dev" };

    private static SearchResult Result(string json, long? count = null) =>
        new(count, SearchRules.ToResult(JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone()).ToList(), TimeSpan.Zero));

    [Fact]
    public void Json_queries_are_sent_as_written_and_ask_for_the_count()
    {
        var body = SearchRules.Body(new SavedSearchQuery { Search = "ignored", Json = """{ "search": "invoice", "facets": ["status"], "count": false }""" });

        Assert.Equal("invoice", (string?)body["search"]);
        Assert.False((bool?)body["count"]);
        Assert.True((bool?)SearchRules.Body(new SavedSearchQuery { Json = """{ "search": "*" }""" })["count"]);
        Assert.Throws<FormatException>(() => SearchRules.Body(new SavedSearchQuery { Json = "[1]" }));
        Assert.Throws<FormatException>(() => SearchRules.Body(new SavedSearchQuery { Json = "{" }));
    }

    [Fact]
    public void Switching_back_to_the_form_keeps_simple_queries_and_refuses_to_drop_extras()
    {
        var simple = new SavedSearchQuery { Search = "a", Filter = "x eq 1", Top = 5 };
        simple.Json = SearchRules.ToJson(simple);
        simple.Search = "changed";

        Assert.Null(SearchRules.FromJson(simple));
        Assert.Equal(("a", "x eq 1", 5, (string?)null), (simple.Search, simple.Filter, simple.Top, simple.Json));

        var rich = new SavedSearchQuery { Json = """{ "search": "*", "vectorQueries": [] }""" };
        Assert.Contains("vectorQueries", SearchRules.FromJson(rich));
        Assert.NotNull(rich.Json);
    }

    [Fact]
    public void An_alert_on_the_newest_document_sorts_by_its_date_itself()
    {
        var query = new SavedSearchQuery { OrderBy = "title asc", Select = "title", Alert = new SearchAlertRule { Condition = SearchAlertCondition.NewestOlderThanHours, DateField = "updated" } };

        var body = SearchRules.AlertBody(query);

        Assert.Equal(("updated desc", "updated", 1), ((string?)body["orderby"], (string?)body["select"], (int?)body["top"]));
        query.Json = """{ "search": "x", "top": 9 }""";
        Assert.Equal(9, (int?)SearchRules.AlertBody(query)["top"]);
    }

    [Theory]
    [InlineData("running", "success", 0, null)]
    [InlineData("running", "", 0, null)]
    [InlineData("running", "inProgress", 0, null)]
    [InlineData("running", "success", 4, Severity.Warning)]
    [InlineData("running", "transientFailure", 4, Severity.Warning)]
    [InlineData("running", "persistentFailure", 0, Severity.Error)]
    [InlineData("error", "success", 0, Severity.Error)]
    public void Judges_an_indexer_by_its_state_and_last_run(string status, string lastResult, long failed, Severity? expected) =>
        Assert.Equal(expected, SearchRules.Evaluate(new IndexerStatus("i", "x") { Status = status, LastResult = lastResult, ItemsFailed = failed })?.Severity);

    [Fact]
    public void Turns_search_documents_into_a_result_grid()
    {
        var result = Result("""
            [ { "@search.score": 1.0, "id": "1", "title": "Kettle", "price": 25, "tags": ["a"] },
              { "@search.score": 0.8, "id": "2", "title": null, "inStock": false } ]
            """).Documents;

        Assert.Equal(["id", "title", "price", "tags", "inStock"], result.Columns);
        Assert.Equal(["1", "Kettle", "25", "[\"a\"]", null], result.Rows[0]);
        Assert.Equal(["2", null, null, null, "false"], result.Rows[1]);
    }

    [Theory]
    [InlineData(SearchAlertCondition.CountBelow, 10, true)]
    [InlineData(SearchAlertCondition.CountAbove, 10, false)]
    [InlineData(SearchAlertCondition.NewestOlderThanHours, 2, true)]
    [InlineData(SearchAlertCondition.NewestOlderThanHours, 8, false)]
    public void Alerts_on_counts_and_on_old_data(SearchAlertCondition condition, double threshold, bool fires)
    {
        var result = Result("""[ { "id": "1", "updated": "2026-11-01T04:00:00Z" } ]""", 1);

        Assert.Equal(fires, SearchRules.Evaluate(new SearchAlertRule { Condition = condition, Threshold = threshold, DateField = "Updated" }, result, T0).Fired);
    }

    [Fact]
    public void An_alert_on_old_data_fires_when_there_is_no_date_to_judge()
    {
        var rule = new SearchAlertRule { Condition = SearchAlertCondition.NewestOlderThanHours, Threshold = 2, DateField = "updated" };

        Assert.Contains("nothing has arrived", SearchRules.Evaluate(rule, Result("[]", 0), T0).Reason);
        Assert.Contains("isn't in the results", SearchRules.Evaluate(rule, Result("""[{"id":"1"}]"""), T0).Reason);
        Assert.Contains("No document has a date", SearchRules.Evaluate(rule, Result("""[{"updated":null}]"""), T0).Reason);
    }

    [Fact]
    public void Indexer_text_carries_its_errors_warnings_and_the_service()
    {
        var indexer = new IndexerStatus("blobs-indexer", "docs")
        {
            Status = "running", LastResult = "transientFailure", ItemsFailed = 2, WarningCount = 1,
            Errors = [SearchRules.ItemText("localId=a.pdf", "Could not parse document", "", "")],
            Warnings = ["b.pdf: Truncated extracted text"],
        };

        var text = SearchRules.IndexerText(indexer, Service);

        Assert.Contains("localId=a.pdf: Could not parse document", text);
        Assert.Contains("Truncated", text);
        Assert.EndsWith("Search service: srch-dev.search.windows.net", text);
    }
}

public class BlobRulesTests
{
    private static readonly BlobWatch Watch = new() { Name = "nightly export", Account = "acct", Container = "exports", Prefix = "daily/", MaxAgeHours = 24 };

    private static BlobWatchResult Newest(double hoursAgo, bool complete = true) => new(Watch, new NewestBlob(new BlobItem("daily/a.csv", 1, T0.AddHours(-hoursAgo), "text/csv"), 5, complete));

    [Fact]
    public void A_watch_is_overdue_when_the_newest_file_is_too_old()
    {
        Assert.Null(BlobRules.Evaluate(Newest(5), T0));
        Assert.Equal(Severity.Warning, BlobRules.Evaluate(Newest(30), T0)!.Value.Severity);
        Assert.Equal(Severity.Error, BlobRules.Evaluate(Newest(60), T0)!.Value.Severity);
        Assert.Equal(Severity.Error, BlobRules.Evaluate(new BlobWatchResult(Watch, new NewestBlob(null, 0, true)), T0)!.Value.Severity);
    }

    [Fact]
    public void When_not_every_file_was_looked_at_it_says_so_and_is_only_a_warning()
    {
        var problem = BlobRules.Evaluate(Newest(60, complete: false), T0)!.Value;

        Assert.Equal(Severity.Warning, problem.Severity);
        Assert.Contains("there may be a newer one", problem.Detail);
    }

    [Fact]
    public void A_watch_that_could_not_be_checked_is_not_judged() => Assert.Null(BlobRules.Evaluate(new BlobWatchResult(Watch, null, Why()), T0));

    [Theory]
    [InlineData("data.json", "application/octet-stream", true)]
    [InlineData("report.pdf", "application/pdf", false)]
    [InlineData("events", "application/x-ndjson", true)]
    [InlineData("book.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", false)]
    public void Knows_which_files_can_be_previewed(string name, string contentType, bool expected) => Assert.Equal(expected, BlobRules.IsText(name, contentType));

    [Fact]
    public void Previews_lay_out_whole_json_and_leave_the_rest_alone()
    {
        Assert.Contains("\n", BlobRules.Preview(Encoding.UTF8.GetBytes("\uFEFF{\"a\":\"é\"}"), "x.json"));
        Assert.Contains("é", BlobRules.Preview(Encoding.UTF8.GetBytes("{\"a\":\"é\"}"), "x.json"));
        Assert.Equal("{\"a\":", BlobRules.Preview("{\"a\":"u8.ToArray(), "x.json"));
    }

    [Theory]
    [InlineData("daily/orders.csv", "orders.csv")]
    [InlineData("a/../../evil.exe", "evil.exe")]
    [InlineData("a\\..\\evil.exe", "evil.exe")]
    [InlineData("time 10:30?.log", "time 10_30_.log")]
    [InlineData("..", "download")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("folder/", "folder")]
    public void Downloaded_names_are_safe_file_names(string name, string expected) => Assert.Equal(expected, DownloadsFolder.SafeName(name));

    [Fact]
    public async Task Downloads_never_replace_a_file_and_leave_nothing_when_they_fail()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ops-downloads-{Guid.NewGuid():N}");
        try
        {
            static Func<Stream, Task> Write(string text) => s => s.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();
            var first = await DownloadsFolder.SaveAsync(folder, "x/a.txt", Write("one"));
            var second = await DownloadsFolder.SaveAsync(folder, "y/a.txt", Write("two"));
            await Assert.ThrowsAsync<IOException>(() => DownloadsFolder.SaveAsync(folder, "a.txt", async s => { await Write("part")(s); throw new IOException("cut off"); }));

            Assert.Equal(["a (2).txt", "a.txt"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
            Assert.Equal(("one", "two"), (File.ReadAllText(first), File.ReadAllText(second)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

public sealed class DataServiceTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();
    private readonly SettingsService _settings;
    private readonly FakeSearch _provider = new();
    private readonly FakeBlobs _files = new();
    private readonly SearchService _search;
    private readonly BlobService _blobs;
    private readonly EnvironmentDefinition _prod = Env("prod", Scope("s1"));

    public DataServiceTests()
    {
        _settings = new SettingsService(new SettingsStore(_db));
        _settings.Update(s => s.Environments.Add(_prod));
        _search = new SearchService([_provider], _settings, new ExplanationEngine([]), new ManualTime(T0));
        _blobs = new BlobService([_files], _settings, new ExplanationEngine([]));
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private MonitorContext Context => new([_prod, Env("k8s", Scope("ctx", "kubernetes"))], T0);

    [Fact]
    public async Task What_a_service_refuses_is_one_blind_spot_and_the_rest_still_shows()
    {
        _provider.Refuse = true;

        var view = await _search.GetAsync([_prod], indexersOnly: false, Ct);

        Assert.Equal("srch", Assert.Single(view.Items).Service.Name);
        var spot = Assert.Single(view.BlindSpots);
        Assert.Contains("indexers", spot.What);
        Assert.Contains("storage", spot.What);
        Assert.EndsWith("of srch in prod", spot.What);
        Assert.Contains("prod", Assert.Single((await new IndexerCheck(_search).RunAsync(Context, Ct)).BlindSpots).What);
    }

    [Fact]
    public async Task A_failing_indexer_is_a_finding_with_its_errors()
    {
        _provider.Indexer = new IndexerStatus("ix", "docs") { Status = "running", LastResult = "persistentFailure", ErrorMessage = "Login failed" };

        var result = await new IndexerCheck(_search).RunAsync(Context, Ct);

        var finding = Assert.Single(result.Findings);
        Assert.Equal((Severity.Error, "prod"), (finding.Severity, finding.EnvironmentName));
        Assert.Contains("Login failed", finding.Detail);
        Assert.Empty(result.BlindSpots);
    }

    [Fact]
    public async Task Saved_searches_with_an_alert_are_run_and_the_others_not()
    {
        _search.Save(new SavedSearchQuery { Name = "No alert", Environment = "prod", Service = "srch", Index = "docs" });
        var watched = new SavedSearchQuery { Name = "Orders", Environment = "Prod", Service = "SRCH", Index = "docs", Alert = new SearchAlertRule { Threshold = 100, Severity = Severity.Error } };
        _search.Save(watched);
        _search.Save(new SavedSearchQuery { Name = "Gone", Environment = "prod", Service = "old", Index = "docs", Alert = new SearchAlertRule() });

        var result = await new SavedSearchCheck(_search).RunAsync(Context, Ct);

        var finding = Assert.Single(result.Findings);
        Assert.Equal((Severity.Error, "Orders: 7 documents (alert below 100)"), (finding.Severity, finding.Title));
        Assert.Contains("'old' isn't in prod", Assert.Single(result.BlindSpots).Reason);
        Assert.Equal(["docs"], _provider.Searched);
    }

    [Fact]
    public async Task Watched_folders_report_late_files_and_what_could_not_be_checked()
    {
        _files.Newest = new NewestBlob(new BlobItem("in/a.csv", 1, T0.AddHours(-30), ""), 1, true);
        _blobs.Save(new BlobWatch { Name = "imports", Environment = "prod", Account = "st", Container = "in" });
        _blobs.Save(new BlobWatch { Name = "gone", Environment = "prod", Account = "old", Container = "in" });
        _blobs.Save(new BlobWatch { Name = "elsewhere", Environment = "test", Account = "st", Container = "in" });

        var result = await new FolderWatchCheck(_blobs, new ManualTime(T0)).RunAsync(Context, Ct);

        Assert.Contains("'imports'", Assert.Single(result.Findings).Title);
        Assert.Equal("'gone' in prod", Assert.Single(result.BlindSpots).What);
    }

    [Fact]
    public async Task Signals_have_documents_storage_and_the_age_of_the_newest_file()
    {
        _files.Newest = new NewestBlob(new BlobItem("in/a.csv", 1, T0.AddHours(-6), ""), 1, true);
        _blobs.Save(new BlobWatch { Name = "imports", Environment = "prod", Account = "st", Container = "in", MaxAgeHours = 12 });

        var samples = (await new DataSignals(_search, _blobs, new ManualTime(T0)).CollectAsync([_prod], Ct)).Value;

        Assert.Equal(
            [(DataSignals.Documents, "srch/docs", 7.0, null), (DataSignals.Storage, "srch", 1.0, 4.0), (DataSignals.NewestAge, "imports", 6.0, 12.0)],
            samples.Select(s => (s.Metric, s.Subject, s.Value, s.Limit)));
    }

    [Fact]
    public async Task The_digest_says_when_all_is_well_and_is_left_out_with_nothing_to_watch()
    {
        var digest = new DataDigest(_search, _blobs, new ManualTime(T0));

        var section = await digest.GetSectionAsync(new Digest.DigestScope([_prod], T0.AddDays(-1)), Ct);

        Assert.Equal("1 indexer and 0 watched folders, no problems found", section!.Summary);
        Assert.Null(DataDigest.Section([], [], [], T0));
    }

    [Fact]
    public void Using_keys_is_off_until_chosen_and_is_never_exported()
    {
        var policy = new SearchKeyPolicy(new DocumentStore(_db));
        Assert.Equal(SearchKeyUse.None, policy.Use);

        policy.Use = SearchKeyUse.AdminKeys;

        Assert.Equal(SearchKeyUse.AdminKeys, new SearchKeyPolicy(new DocumentStore(_db)).Use);
        Assert.DoesNotContain("AdminKeys", SettingsTransfer.Export(_settings.Current), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeSearch : ISearchProvider
    {
        public bool Refuse { get; set; }
        public IndexerStatus Indexer { get; set; } = new("ix", "docs") { Status = "running", LastResult = "success" };
        public List<string> Searched { get; } = [];
        public string Provider => "fake";
        public string SourceName => "Fake search";

        public Task<ProviderResult<IReadOnlyList<SearchServiceInfo>>> ListServicesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<SearchServiceInfo>>([new("fake", "/srch", "srch", "srch.example")], []));

        public Task<IReadOnlyList<IndexStats>> GetIndexesAsync(SearchServiceInfo service, CancellationToken cancellationToken) => Answer<IReadOnlyList<IndexStats>>([new("docs", 7, 1024)]);

        public Task<IReadOnlyList<IndexerStatus>> GetIndexersAsync(SearchServiceInfo service, CancellationToken cancellationToken) => Answer<IReadOnlyList<IndexerStatus>>([Indexer]);

        public Task<SearchStorage> GetStorageAsync(SearchServiceInfo service, CancellationToken cancellationToken) => Answer(new SearchStorage(1 << 20, 4 << 20));

        public Task<SearchResult> SearchAsync(SearchServiceInfo service, string index, JsonObject body, CancellationToken cancellationToken)
        {
            Searched.Add(index);
            return Answer(new SearchResult(7, SearchRules.ToResult([], TimeSpan.Zero)));
        }

        private Task<T> Answer<T>(T value) => Refuse ? Task.FromException<T>(new ExplainedException(Why())) : Task.FromResult(value);
    }

    private sealed class FakeBlobs : IBlobProvider
    {
        public NewestBlob Newest { get; set; } = new(null, 0, true);
        public string Provider => "fake";
        public string SourceName => "Fake files";

        public Task<ProviderResult<IReadOnlyList<StorageAccountInfo>>> ListAccountsAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<StorageAccountInfo>>([new("fake", "/st", "st", "https://st.example")], []));

        public Task<IReadOnlyList<string>> ListContainersAsync(StorageAccountInfo account, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<BlobListing> ListAsync(StorageAccountInfo account, string container, string prefix, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<byte[]> ReadStartAsync(StorageAccountInfo account, string container, string name, int maxBytes, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DownloadAsync(StorageAccountInfo account, string container, string name, Stream destination, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<NewestBlob> NewestAsync(StorageAccountInfo account, string container, string prefix, CancellationToken cancellationToken) => Task.FromResult(Newest);
    }
}
