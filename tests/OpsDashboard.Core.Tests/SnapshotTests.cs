using System.Text.Json;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Snapshots;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Environments;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

internal static class Snap
{
    public static SnapshotResource Resource(string name, string? sku = "S1", Dictionary<string, string>? tags = null, string properties = """{"a":1}""") =>
        new($"/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/sites/{name}", name, "microsoft.web/sites")
        {
            Provider = "fake", Group = "rg", Location = "uksouth", Sku = sku, Tags = tags ?? [], Properties = ResourceProperties.Flatten(JsonDocument.Parse(properties).RootElement),
        };

    public static readonly Guid Env = Guid.NewGuid();

    public static Snapshot Of(DateTimeOffset at, params SnapshotResource[] resources) => new() { EnvironmentId = Env, EnvironmentName = "prod", TakenAt = at, Scopes = ["fake:s"], Resources = resources };
}

public class SnapshotDiffTests
{
    private static SnapshotDiff Compare(SnapshotResource before, SnapshotResource after) => SnapshotDiff.Compare([before], [after]);

    [Fact]
    public void Identical_inventories_have_no_changes() =>
        Assert.False(SnapshotDiff.Compare([Snap.Resource("a"), Snap.Resource("b")], [Snap.Resource("a"), Snap.Resource("b")]).HasChanges);

    [Fact]
    public void Detects_added_and_removed_resources()
    {
        var diff = SnapshotDiff.Compare([Snap.Resource("a"), Snap.Resource("old")], [Snap.Resource("a"), Snap.Resource("new")]);

        Assert.Equal("new", Assert.Single(diff.Added).Resource.Name);
        var removed = Assert.Single(diff.Removed);
        Assert.Equal("old", removed.Resource.Name);
        Assert.True(removed.Significant);
        Assert.Equal("1 added, 1 removed", diff.Counts(T0).ToString());
    }

    [Fact]
    public void Resource_ids_are_compared_whatever_their_case()
    {
        var before = Snap.Resource("a");

        Assert.False(Compare(before, before with { Id = before.Id.ToUpperInvariant() }).HasChanges);
    }

    [Fact]
    public void Sku_change_is_significant()
    {
        var change = Assert.Single(Compare(Snap.Resource("a", "S1"), Snap.Resource("a", "P1v3")).Modified);

        Assert.True(change.Significant);
        Assert.Contains("SKU S1 → P1v3", change.Changes);
    }

    [Fact]
    public void Tag_changes_are_described()
    {
        var change = Assert.Single(Compare(
            Snap.Resource("a", tags: new() { ["env"] = "dev", ["owner"] = "x", ["Team"] = "ops" }),
            Snap.Resource("a", tags: new() { ["env"] = "prod", ["cost"] = "1", ["team"] = "ops" })).Modified);

        Assert.False(change.Significant);
        Assert.Equal(["tag cost added (1)", "tag env: dev → prod", "tag owner removed"], change.Changes);
    }

    [Fact]
    public void Property_changes_list_the_changed_paths()
    {
        var diff = Compare(
            Snap.Resource("a", properties: """{"siteConfig":{"alwaysOn":false,"http20":true}}"""),
            Snap.Resource("a", properties: """{"siteConfig":{"alwaysOn":true,"http20":true}}"""));

        Assert.Equal("siteConfig.alwaysOn: False → True", Assert.Single(Assert.Single(diff.Modified).Changes));
    }

    [Fact]
    public void Properties_that_change_by_themselves_are_not_changes() =>
        Assert.False(Compare(
            Snap.Resource("a", properties: """{"x":1,"lastModifiedTimeUtc":"2026-01-01","provisioningState":"Updating","etag":"1"}"""),
            Snap.Resource("a", properties: """{"x":1,"lastModifiedTimeUtc":"2026-02-01","provisioningState":"Succeeded","etag":"2"}""")).HasChanges);

    [Fact]
    public void Settings_that_only_look_like_times_are_kept()
    {
        var kept = ResourceProperties.Flatten(JsonDocument.Parse("""{"runtime":"dotnet","timeZone":"UTC","idleTimeoutInMinutes":4,"updateDomain":2,"startDate":"2026-01-01"}""").RootElement);

        Assert.Equal(["idleTimeoutInMinutes", "runtime", "timeZone", "updateDomain"], kept.Keys);
    }

    [Fact]
    public void Nothing_that_could_be_a_secret_is_kept()
    {
        const string json = """
            { "adminPassword": "hunter2", "allowSharedKeyAccess": true, "count": 3,
              "env": [ { "name": "DB", "value": "hunter2" }, { "name": "FROM_VAULT", "secretRef": "hunter2" } ],
              "secrets": [ { "x": "hunter2" } ],
              "source": "Server=db;User Id=app;Password=hunter2;", "webhook": "https://hook.example/run?a=1&sig=hunter2",
              "repo": "https://jo:hunter2@git.example/x", "endpoint": "https://api.example/" }
            """;

        var flat = ResourceProperties.Flatten(JsonDocument.Parse(json).RootElement);

        Assert.DoesNotContain(flat, p => p.Value.Contains("hunter2"));
        Assert.Equal("True", flat["allowSharedKeyAccess"]);
        Assert.Equal("DB", flat["env[0].name"]);
        Assert.Equal(ResourceProperties.Hidden, flat["env[0].value"]);
        Assert.Equal("https://api.example/", flat["endpoint"]);
    }

    [Fact]
    public void An_incomplete_snapshot_does_not_make_resources_look_removed_or_added()
    {
        var full = Snap.Of(T0, Snap.Resource("a"), Snap.Resource("b"));
        var partial = Snap.Of(T0.AddDays(1), Snap.Resource("a", "P1")) with { Complete = false };

        var later = SnapshotDiff.Compare(full, partial);
        Assert.Empty(later.Removed);
        Assert.Single(later.Modified);
        Assert.Single(later.Notes);
        Assert.Empty(SnapshotDiff.Compare(partial, full).Added);
    }

    [Fact]
    public void A_change_of_scopes_is_not_a_change_of_resources()
    {
        var diff = SnapshotDiff.Compare(Snap.Of(T0, Snap.Resource("a")), Snap.Of(T0.AddDays(1), Snap.Resource("b")) with { Scopes = ["fake:s", "fake:t"] });

        Assert.False(diff.HasChanges);
        Assert.Contains("scopes changed", Assert.Single(diff.Notes));
    }

    [Fact]
    public void Ignored_types_are_left_out() =>
        Assert.False(SnapshotDiff.Compare(Snap.Of(T0), Snap.Of(T0, Snap.Resource("a")), ["Microsoft.Web/sites"]).HasChanges);
}

public class CostAnalyzerTests
{
    private static readonly DateOnly Today = new(2026, 10, 29);

    private static CostLine Line(string group, string service, int daysAgo, decimal amount, string currency = "GBP", string scope = "sub") => new(scope, group, service, Today.AddDays(-daysAgo), amount, currency);

    private static IEnumerable<CostLine> Daily(string group, string service, decimal perDay) => Enumerable.Range(2, 7).Select(i => Line(group, service, i, perDay));

    private static IReadOnlyList<CostAlert> Analyze(IEnumerable<CostLine> lines) => CostAnalyzer.Analyze(lines.ToList(), Today, percentThreshold: 25, amountThreshold: 20);

    [Fact]
    public void Flags_a_spike_over_both_thresholds()
    {
        var alert = Assert.Single(Analyze(Daily("rg-app", "App Service", 100).Append(Line("rg-app", "App Service", 1, 180))));

        Assert.Equal((CostAlertKind.Spike, 180m, 100m, Severity.Warning), (alert.Kind, alert.Latest.Amount, alert.Baseline.Amount, alert.Severity));
        Assert.Equal("rg-app cost is up 80%", alert.Title);
    }

    [Fact]
    public void More_than_double_is_an_error() =>
        Assert.Equal(Severity.Error, Assert.Single(Analyze(Daily("rg", "SQL", 100).Append(Line("rg", "SQL", 1, 201)))).Severity);

    [Fact]
    public void Ignores_small_absolute_increases() => // +50%, but only 5 a day more
        Assert.Empty(Analyze(Daily("rg", "Storage", 10).Append(Line("rg", "Storage", 1, 15))));

    [Fact]
    public void Ignores_large_resource_groups_with_a_small_relative_change() => // 30 a day more, but only 3%
        Assert.Empty(Analyze(Daily("rg", "SQL", 1000).Append(Line("rg", "SQL", 1, 1030))));

    [Fact]
    public void Flags_a_service_that_started_costing_money()
    {
        var alert = Assert.Single(Analyze(Daily("rg", "App Service", 50).Append(Line("rg", "App Service", 1, 50)).Append(Line("rg", "Azure Cosmos DB", 1, 12))));

        Assert.Equal((CostAlertKind.NewService, "Azure Cosmos DB", Severity.Info), (alert.Kind, alert.Service, alert.Severity));
    }

    [Fact]
    public void A_brand_new_resource_group_is_not_a_new_service() => Assert.Empty(Analyze([Line("rg-new", "Functions", 1, 5)]));

    [Fact]
    public void Groups_of_the_same_name_in_two_subscriptions_and_currencies_are_apart()
    {
        var lines = Daily("rg", "SQL", 100).Append(Line("rg", "SQL", 1, 100)).Append(Line("rg", "SQL", 1, 100, scope: "other"));

        var alert = Assert.Single(Analyze(lines));
        Assert.Equal("other", alert.ScopeId);
        Assert.Equal("rg cost started", alert.Title);
    }

    [Fact]
    public void When_yesterdays_cost_has_not_arrived_the_day_before_is_judged()
    {
        var lines = Enumerable.Range(3, 7).Select(i => Line("rg", "SQL", i, 100)).Append(Line("rg", "SQL", 2, 180)).Append(Line("rg", "SQL", 0, 1)).ToList();

        Assert.Equal(Today.AddDays(-2), CostAnalyzer.LatestDay(lines, Today));
        Assert.Equal(180, Assert.Single(Analyze(lines)).Latest.Amount);
    }

    [Fact]
    public void Adds_up_the_month_per_currency_and_the_table_rows()
    {
        var lines = Daily("rg", "SQL", 10).Append(Line("rg", "SQL", 1, 20)).Append(Line("rg", "SQL", 40, 999)).ToList();

        Assert.Equal([new Money(90, "GBP"), new Money(5, "USD")], CostAnalyzer.MonthToDate(lines.Append(Line("rg", "SQL", 1, 5, "USD")), Today));
        Assert.Equal([new CostRow("SQL", 90, 20, 10)], CostAnalyzer.Breakdown(lines, Today, l => l.Service));
        Assert.Equal(100, new CostRow("SQL", 90, 20, 10).ChangePercent);
    }

    [Fact]
    public void The_chart_has_a_line_per_service_with_zeroes_for_days_without_cost()
    {
        var chart = CostAnalyzer.Chart([.. Daily("rg", "SQL", 10), Line("rg", "Storage", 4, 9), Line("rg", "SQL", 0, 3)], Today, l => l.Service)!;

        var series = chart.Panels.SelectMany(p => p).ToDictionary(s => s.Name);
        Assert.Equal(["SQL", "Storage"], series.Keys.Order());
        Assert.Equal([0, 0, 0, 0, 9, 0, 0], series["Storage"].Points.Select(p => p.Value));
        Assert.Null(CostAnalyzer.Chart([], Today, l => l.Service));
    }
}

public sealed class SnapshotServiceTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();
    private readonly ManualTime _time = new(T0);
    private readonly EnvironmentDefinition _prod = Env("prod", Scope("s1"));
    private readonly SnapshotStore _store;
    private readonly SnapshotService _service;
    private Func<ProviderResult<IReadOnlyList<CloudResource>>> _resources = () => new([FakeInventory.Resource("fake", "a"), FakeInventory.Resource("fake", "b")], []);
    private Func<ProviderResult<IReadOnlyList<CostLine>>> _costs = () => new([], []);

    public SnapshotServiceTests()
    {
        var settings = new SettingsService(new SettingsStore(_db));
        settings.Update(s => s.Environments.Add(_prod));
        var explanations = new ExplanationEngine([]);
        IResourceInventoryProvider[] inventories = [new FakeInventory("fake", _ => _resources())];
        _store = new SnapshotStore(_db);
        _service = new SnapshotService(new ResourceInventoryService(inventories, explanations), inventories, [new FakeCost(() => _costs())], _store, settings, explanations, _time);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<MonitorResult> CheckAsync() => new SnapshotCheck(_service, new ExplanationEngine([])).RunAsync(new MonitorContext([_prod], _time.Now), Ct);

    private Task<MonitorResult> CheckCostAsync() => new CostCheck(_service).RunAsync(new MonitorContext([_prod], _time.Now), Ct);

    [Fact]
    public async Task A_snapshot_is_kept_whole_with_what_changed_since_the_last()
    {
        _costs = () => new([new CostLine("s1", "group", "SQL", DateOnly.FromDateTime(T0.UtcDateTime), 12.5m, "GBP")], []);
        var first = await _service.TakeAsync(_prod, Ct);
        _time.Advance(TimeSpan.FromHours(12));
        _resources = () => new([FakeInventory.Resource("fake", "a")], []);
        await _service.TakeAsync(_prod, Ct);

        var list = _service.List(_prod);
        Assert.Equal(2, list.Count);
        Assert.Null(list[1].Changes);
        Assert.Equal((1, "b removed", T0), (list[0].Changes!.Removed, list[0].Changes!.Examples, list[0].Changes!.Since));
        Assert.Equal([new Money(12.5m, "GBP")], list[0].MonthToDate);

        var read = _service.Get(first.Id)!;
        Assert.Equal(["a", "b"], read.Resources.Select(r => r.Name));
        Assert.Equal(first.Costs, read.Costs);
    }

    [Fact]
    public async Task Old_snapshots_are_dropped_beyond_the_limit()
    {
        for (var i = 0; i < SnapshotStore.KeepPerEnvironment + 2; i++)
        {
            await _service.TakeAsync(_prod, Ct);
            _time.Advance(TimeSpan.FromHours(1));
        }

        var list = _service.List(_prod);
        Assert.Equal(SnapshotStore.KeepPerEnvironment, list.Count);
        Assert.Equal(T0.AddHours(2), list[^1].TakenAt);
    }

    [Fact]
    public async Task A_removed_resource_stays_flagged_for_a_day()
    {
        Assert.Empty((await CheckAsync()).Findings);
        _resources = () => new([FakeInventory.Resource("fake", "a")], []);

        var counts = new List<int>();
        for (var i = 0; i < 4; i++)
        {
            _time.Advance(TimeSpan.FromHours(12));
            counts.Add((await CheckAsync()).Findings.Count);
        }

        Assert.Equal([1, 1, 0, 0], counts);
    }

    [Fact]
    public async Task A_failed_read_is_a_blind_spot_and_keeps_nothing()
    {
        _resources = () => throw new HttpRequestException("offline");

        var result = await CheckAsync();

        Assert.Equal("prod", Assert.Single(result.BlindSpots).What);
        Assert.Empty(_service.List(_prod));
    }

    [Fact]
    public async Task Unread_cost_is_only_a_blind_spot_of_the_cost_check()
    {
        _costs = () => new([], [new BlindSpot("Fake cost", "subscription s1", "No access")]);

        Assert.Empty((await CheckAsync()).BlindSpots);
        Assert.Equal("subscription s1 (prod)", Assert.Single((await CheckCostAsync()).BlindSpots).What);
    }

    [Fact]
    public async Task A_cost_jump_is_one_finding_while_it_lasts_and_is_in_the_digest()
    {
        var today = DateOnly.FromDateTime(T0.UtcDateTime);
        _costs = () => new([.. Enumerable.Range(2, 7).Select(i => new CostLine("s1", "rg", "SQL", today.AddDays(-i), 100, "GBP")), new CostLine("s1", "rg", "SQL", today.AddDays(-1), 300, "GBP")], []);
        await CheckAsync();

        var finding = Assert.Single((await CheckCostAsync()).Findings);
        Assert.Equal((Severity.Error, "prod"), (finding.Severity, finding.EnvironmentName));
        Assert.DoesNotContain("2026", finding.Key);
        var section = await new SnapshotDigest(_service).GetSectionAsync(new DigestScope([_prod], T0.AddDays(-1)), Ct);
        Assert.True(section!.NeedsAttention);
        Assert.Equal("rg cost is up 200%", section.Items[0].Title);
    }

    [Fact]
    public async Task The_timeline_gets_one_entry_per_snapshot_with_changes()
    {
        await _service.TakeAsync(_prod, Ct);
        _time.Advance(TimeSpan.FromHours(12));
        await _service.TakeAsync(_prod, Ct);
        _time.Advance(TimeSpan.FromHours(12));
        _resources = () => new([FakeInventory.Resource("fake", "a")], []);
        await _service.TakeAsync(_prod, Ct);

        var changes = (await new SnapshotChanges(_store).GetChangesAsync(new ChangeQuery([_prod], T0, T0.AddDays(2)), Ct)).Value;

        var change = Assert.Single(changes);
        Assert.Equal(("prod resources: 1 removed", T0.AddHours(24)), (change.Title, change.At));
        Assert.Contains("b removed", change.Detail);
    }

    [Fact]
    public void Many_removals_at_once_are_summed_up()
    {
        var before = Snap.Of(T0, [.. Enumerable.Range(0, 20).Select(i => Snap.Resource($"r{i}"))]);
        var after = Snap.Of(T0.AddDays(1));

        var findings = SnapshotFindings.Changes(SnapshotDiff.Compare(before, after), before, after).ToList();

        Assert.Equal(16, findings.Count);
        Assert.StartsWith("5 more resources", findings[^1].Title);
        Assert.Equal(16, findings.Select(f => f.Key).Distinct().Count());
    }

    private sealed class FakeCost(Func<ProviderResult<IReadOnlyList<CostLine>>> lines) : ICostProvider
    {
        public string Provider => "fake";

        public string SourceName => "Fake cost";

        public Task<ProviderResult<IReadOnlyList<CostLine>>> GetDailyAsync(IReadOnlyList<CloudScope> scopes, DateOnly from, DateOnly to, CancellationToken cancellationToken) => Task.FromResult(lines());
    }
}
