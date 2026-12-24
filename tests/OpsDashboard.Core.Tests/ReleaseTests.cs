using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Releases;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Core.Telemetry;
using OpsDashboard.Plugins.Releases;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public class VersionTrackerTests
{
    private static readonly DateTimeOffset WindowStart = T0.AddHours(-72);

    private static VersionObservation Seen(string version, double firstSeenHoursAgo, long recent, string service = "Payments", double lastSeenHoursAgo = 0) =>
        new(service, version, T0.AddHours(-firstSeenHoursAgo), T0.AddHours(-lastSeenHoursAgo), 1000, recent);

    private static Dictionary<string, ServiceState> Known(string current, params string[] versions) => new() { ["Payments"] = new(current, versions) };

    private static (IReadOnlyList<DetectedRelease> Releases, Dictionary<string, ServiceState> State) Detect(Dictionary<string, ServiceState> known, params VersionObservation[] observed) =>
        VersionTracker.Detect(observed, known, T0, WindowStart);

    [Fact]
    public void First_check_reports_versions_that_appeared_inside_the_window()
    {
        var (releases, state) = Detect([], Seen("1.0", 72, 0, lastSeenHoursAgo: 30), Seen("1.1", 30, 0, lastSeenHoursAgo: 2), Seen("1.2", 2, 500));

        Assert.Equal(["1.1", "1.2"], releases.Select(r => r.Version));
        Assert.Equal("1.0", releases[0].PreviousVersion);
        Assert.Equal(T0.AddHours(-2), releases[1].DetectedAt);
        Assert.Equal("1.2", state["Payments"].Current);
    }

    [Fact]
    public void Versions_already_running_when_the_window_opens_are_not_releases()
    {
        var (releases, _) = Detect([], Seen("1.0", 72, 400), Seen("1.1", 71.8, 100));

        Assert.Empty(releases);
    }

    [Fact]
    public void A_new_version_since_the_last_check_is_one_release()
    {
        var (releases, state) = Detect(Known("1.1", "1.1"), Seen("1.1", 30, 20), Seen("1.2", 0.2, 480));

        var release = Assert.Single(releases);
        Assert.Equal(("1.2", "1.1", false), (release.Version, release.PreviousVersion, release.IsRollback));
        Assert.Equal("1.2", state["Payments"].Current);
        Assert.Equal(["1.1", "1.2"], state["Payments"].Versions);
    }

    [Fact]
    public void Two_deployments_between_checks_are_two_releases_each_replacing_the_one_before()
    {
        var (releases, _) = Detect(Known("1.1", "1.1"), Seen("1.1", 30, 0, lastSeenHoursAgo: 1), Seen("1.2", 1, 0, lastSeenHoursAgo: 0.5), Seen("1.3", 0.5, 480));

        Assert.Equal([("1.2", "1.1"), ("1.3", "1.2")], releases.Select(r => (r.Version, r.PreviousVersion!)));
    }

    [Fact]
    public void Nothing_new_means_no_releases() =>
        Assert.Empty(Detect(Known("1.2", "1.1", "1.2"), Seen("1.1", 30, 0, lastSeenHoursAgo: 2), Seen("1.2", 2, 500)).Releases);

    [Fact]
    public void A_canary_is_reported_once_and_not_again_when_it_takes_over()
    {
        // 1.2 starts on a few instances while 1.1 still serves most traffic; at the next check 1.2 serves everything.
        var (first, state) = Detect(Known("1.1", "1.1"), Seen("1.1", 30, 450), Seen("1.2", 0.5, 50));
        var (second, after) = Detect(state, Seen("1.1", 30, 0, lastSeenHoursAgo: 0.3), Seen("1.2", 0.5, 500));

        Assert.Equal("1.2", Assert.Single(first).Version);
        Assert.Empty(second);
        Assert.Equal("1.2", after["Payments"].Current);
    }

    [Fact]
    public void Going_back_to_an_older_version_is_a_rollback()
    {
        var rollback = Assert.Single(Detect(Known("1.2", "1.1", "1.2"), Seen("1.1", 30, 500), Seen("1.2", 1, 3)).Releases);

        Assert.Equal(("1.1", "1.2", true, T0), (rollback.Version, rollback.PreviousVersion, rollback.IsRollback, rollback.DetectedAt));
    }

    [Fact]
    public void Two_versions_sharing_the_traffic_do_not_flap_between_releases_and_rollbacks()
    {
        var state = Known("1.2", "1.1", "1.2");
        foreach (var (old, current) in new[] { (260, 240), (240, 260), (300, 200) })
        {
            (var releases, state) = Detect(state, Seen("1.1", 30, old), Seen("1.2", 20, current));
            Assert.Empty(releases);
        }
        Assert.Equal("1.2", state["Payments"].Current);
    }

    [Fact]
    public void Services_are_tracked_independently_and_ones_not_seen_are_remembered()
    {
        var known = Known("1.1", "1.1");
        known["Shop"] = new("7.0", ["7.0"]);
        known["Quiet"] = new("2.0", ["2.0"]);

        var (releases, state) = Detect(known, Seen("1.1", 30, 100), Seen("7.0", 50, 10, "Shop"), Seen("7.1", 0.3, 300, "Shop"));

        Assert.Equal(("Shop", "7.1"), (Assert.Single(releases).Service, releases[0].Version));
        Assert.Equal("2.0", state["Quiet"].Current);
    }

    [Fact]
    public void What_runs_where_marks_the_environments_that_differ()
    {
        var (dev, test, prod) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        IReadOnlyDictionary<string, ServiceState> Runs(params (string Service, string Version)[] all) => all.ToDictionary(a => a.Service, a => new ServiceState(a.Version, [a.Version]));
        var release = new Release { EnvironmentId = dev, Service = "api", Version = "2" };

        var rows = VersionMatrix.Build([(dev, Runs(("api", "2"), ("web", "5"))), (test, Runs(("api", "1"), ("web", "4"))), (prod, Runs(("api", "1")))], [release]);

        Assert.Equal(["api", "web"], rows.Select(r => r.Service));
        Assert.Equal((true, release), (rows[0].Cells[dev].Differs, rows[0].Cells[dev].Release));
        Assert.False(rows[0].Cells[test].Differs);
        Assert.Null(rows[0].Cells[prod].Release);
        // No majority: both are marked.
        Assert.All(rows[1].Cells.Values, c => Assert.True(c.Differs));
    }
}

public class ReleaseAnalyzerTests
{
    private static readonly HealthWindow Normal = new(6000, 12, 300, 6, 60);

    private static (ReleaseStatus Status, List<Regression> Regressions) Evaluate(HealthWindow after, int minutes, ExceptionChange[]? exceptions = null, DependencyChange[]? calls = null) =>
        ReleaseAnalyzer.Evaluate(new ReleaseMetrics(Normal, after, exceptions ?? [], calls ?? []), TimeSpan.FromMinutes(minutes));

    [Fact]
    public void Healthy_once_settled_watching_until_then_and_no_traffic_when_it_barely_ran()
    {
        Assert.Equal(ReleaseStatus.Healthy, Evaluate(new(5800, 13, 320, 5, 60), 70).Status);
        Assert.Equal(ReleaseStatus.Watching, Evaluate(new(900, 2, 310, 1, 10), 10).Status);
        Assert.Equal(ReleaseStatus.NoTraffic, Evaluate(new(4, 0, 0, 0, 60), 90).Status);
    }

    [Fact]
    public void Failure_rate_jump_is_degraded_straight_away()
    {
        var (status, regressions) = Evaluate(new(1000, 80, 310, 2, 10), 10);

        Assert.Equal(ReleaseStatus.Degraded, status);
        var regression = Assert.Single(regressions);
        Assert.Equal(Severity.Error, regression.Severity);
        Assert.Contains("0.2% to 8%", regression.Title);
    }

    [Fact]
    public void Small_wobbles_are_not_regressions()
    {
        // Failures 0.2% → 0.6% (under the 1 point minimum); P95 300 → 420 ms (under 1.5×).
        var (status, regressions) = Evaluate(new(5000, 30, 420, 8, 60), 70);

        Assert.Equal(ReleaseStatus.Healthy, status);
        Assert.Empty(regressions);
    }

    [Fact]
    public void Flags_slowdowns_new_exceptions_and_failing_calls()
    {
        var (status, regressions) = Evaluate(new(5000, 14, 1400, 50, 60), 70,
            [new("NullReferenceException at Checkout.Apply", 40, 0, true, "Object reference not set", "op1"), new("TimeoutException at Db.Query", 3, 2, false, "Timeout", "op2")],
            [new("payments-api", 1000, 2, 900, 120), new("redis", 5000, 0, 4800, 1)]);

        Assert.Equal(ReleaseStatus.Degraded, status);
        Assert.Contains(regressions, r => r.Title.StartsWith("Slower") && r.Severity == Severity.Error);
        Assert.Contains(regressions, r => r.Title.StartsWith("Exceptions up"));
        Assert.Contains(regressions, r => r.Title.Contains("NullReferenceException"));
        Assert.DoesNotContain(regressions, r => r.Title.Contains("TimeoutException"));
        Assert.Contains(regressions, r => r.Title.Contains("payments-api"));
        Assert.DoesNotContain(regressions, r => r.Title.Contains("redis"));
    }

    [Fact]
    public void Rows_from_several_resources_are_added_up()
    {
        var window = new ReleaseWindow("api", "2", "1", T0, T0.AddMinutes(30));
        var m = ReleaseAnalyzer.Combine(new ReleaseMeasurement(
            [new(false, 100, 1, 200), new(true, 300, 6, 250), new(true, 10, 1, 9000)],
            [new("A", 0, 0, 4, "", "", "T", "", ""), new("A", 0, 0, 2, "boom", "op", "", "", ""), new("B", 9, 1, 0, "old", "", "", "", "")],
            [new("db", false, 50, 0, "SQL", []), new("db", true, 40, 10, "SQL", ["40613"]), new("db", true, 40, 0, "SQL", [])]), window);

        Assert.Equal((100L, 310L, 7L), (m.Before.Requests, m.After.Requests, m.After.Failures));
        Assert.Equal(250, m.After.P95Ms); // the busiest resource's
        Assert.Equal((60d, 30d), (m.Before.Minutes, m.After.Minutes));
        Assert.Equal((6L, true, "boom", "op"), (m.Exceptions[0].After, m.Exceptions[0].IsNew, m.Exceptions[0].Message, m.Exceptions[0].SampleOperationId));
        Assert.False(m.Exceptions[1].IsNew);
        var db = Assert.Single(m.Dependencies);
        Assert.Equal((50L, 80L, 10L), (db.BeforeTotal, db.AfterTotal, db.AfterFailed));
        Assert.Equal(["40613"], db.FailedCodes);
    }

    [Fact]
    public void Compared_until_a_look_after_the_hour_is_up_and_not_past_a_week()
    {
        Release At(double hoursAgo, ReleaseStatus status, double? checkedHoursAgo) => new()
        {
            DetectedAt = T0.AddHours(-hoursAgo), Status = status, LastChecked = checkedHoursAgo is { } c ? T0.AddHours(-c) : null,
        };

        Assert.True(ReleaseAnalyzer.IsDue(At(0.5, ReleaseStatus.Watching, 0.1), T0));
        Assert.True(ReleaseAnalyzer.IsDue(At(5, ReleaseStatus.Degraded, 4.5), T0)); // judged early
        Assert.False(ReleaseAnalyzer.IsDue(At(5, ReleaseStatus.Degraded, 3), T0));
        Assert.False(ReleaseAnalyzer.IsDue(At(24 * 8, ReleaseStatus.Watching, null), T0));
    }

    [Fact]
    public void A_bad_release_is_a_finding_while_that_version_runs_and_for_a_day()
    {
        var release = new Release
        {
            EnvironmentName = "prod", Service = "api", Version = "2", PreviousVersion = "1", DetectedAt = T0.AddHours(-2), Status = ReleaseStatus.Degraded,
            Regressions = [new(Severity.Error, "Failure rate up from 0.2% to 8%"), new(Severity.Warning, "Slower")],
        };

        var finding = ReleaseAnalyzer.Finding(release, "2", T0)!;

        Assert.Equal(("release|prod|api|2", Severity.Error, "prod"), (finding.Key, finding.Severity, finding.EnvironmentName));
        Assert.Contains("replacing 1", finding.Detail);
        Assert.Null(ReleaseAnalyzer.Finding(release, "3", T0));
        Assert.Null(ReleaseAnalyzer.Finding(release, "2", T0.AddDays(1)));
        release.Status = ReleaseStatus.Healthy;
        Assert.Null(ReleaseAnalyzer.Finding(release, "2", T0));
    }
}

public sealed class ReleaseServiceTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();
    private readonly ManualTime _time = new(T0);
    private readonly FakeTelemetry _telemetry = new("fake");
    private readonly FakeCi _ci = new();
    private readonly FakeHistory _history = new();
    private readonly EnvironmentDefinition _prod = Env("prod", Scope("s1"));
    private readonly SettingsService _settings;
    private readonly ServiceCatalogService _catalog;
    private readonly ReleaseService _service;

    public ReleaseServiceTests()
    {
        var explanations = new ExplanationEngine(CommonRules.All);
        var documents = new DocumentStore(_db);
        _settings = new SettingsService(new SettingsStore(_db));
        _catalog = new ServiceCatalogService(_settings);
        _service = new ReleaseService(new TelemetryService([_telemetry], new ChangeService([], explanations), [], _catalog, documents, explanations, _time),
            [_ci], [_history], _catalog, documents, explanations, _time);
    }

    public void Dispose() => _db.Dispose();

    private sealed class FakeCi : ICiProvider
    {
        public Exception? Fails { get; set; }
        public int TriggersAsked { get; private set; }
        public string Name => "CI";
        public string ExampleUrl => "https://ci.example/repo";
        public bool Reads(string? repositoryUrl) => repositoryUrl?.StartsWith("https://ci.example/") == true;
        public bool Reads(BuildReference build) => true;

        public Task<ReleaseChanges> GetChangesAsync(string repositoryUrl, string version, string? previousVersion, CancellationToken cancellationToken) =>
            Fails is null ? Task.FromResult(new ReleaseChanges { Commit = "abc", Commits = [new CommitInfo("abc", $"{previousVersion}..{version}", "", null, "")] }) : Task.FromException<ReleaseChanges>(Fails);

        public Task<BuildTrigger?> GetTriggerAsync(BuildReference build, CancellationToken cancellationToken)
        {
            TriggersAsked++;
            return Fails is null ? Task.FromResult<BuildTrigger?>(new BuildTrigger("schedule", "")) : Task.FromException<BuildTrigger?>(Fails);
        }
    }

    private sealed class FakeHistory : IDeploymentHistoryProvider
    {
        public List<AppDeployment> Items { get; } = [];
        public int Reads { get; private set; }
        public string Provider => "fake";
        public string SourceName => "Fake deployments";

        public Task<ProviderResult<IReadOnlyList<AppDeployment>>> ListAsync(IReadOnlyList<CloudScope> scopes, DateTimeOffset since, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(new ProviderResult<IReadOnlyList<AppDeployment>>([.. Items], []) { Commands = ["history"] });
        }

        public Task<DeploymentFailure> ExplainAsync(AppDeployment deployment, CancellationToken cancellationToken) => Task.FromResult(new DeploymentFailure(Why(), []));
    }

    private static VersionObservation Seen(string service, string version, double hoursAgo, long recent) => new(service, version, T0.AddHours(-hoursAgo), T0, 1000, recent);

    private void Released(string service = "api")
    {
        _telemetry.Versions = () => [Seen(service, "1", 72, 1), Seen(service, "2", 0.5, 500)];
        _telemetry.Measurement = w => new([new(false, 1000, 1, 200), new(true, 1000, 100, 200)], [], []);
    }

    [Fact]
    public async Task A_check_finds_compares_and_keeps_a_release_once()
    {
        Released();
        var changed = 0;
        _service.Changed += () => changed++;

        var first = await _service.CheckAsync([_prod], TestContext.Current.CancellationToken);
        var second = await _service.CheckAsync([_prod], TestContext.Current.CancellationToken);

        Assert.Equal("2", Assert.Single(first.New).Version);
        Assert.Empty(second.New);
        var release = Assert.Single(_service.List([_prod]));
        Assert.Equal((ReleaseStatus.Degraded, "prod", 2), (release.Status, release.EnvironmentName, changed));
        Assert.Equal(["see it"], release.Commands);
        Assert.Equal("2", _service.GetVersions(_prod)!.Services["api"].Current);
        Assert.Equal(release.Id, Assert.Single(_service.Matrix([_prod])).Cells[_prod.Id].Release!.Id);
    }

    [Fact]
    public async Task Services_without_a_version_are_named_and_hidden_ones_left_out()
    {
        _telemetry.Versions = () => [Seen("func", "", 72, 5), Seen("api", "1", 72, 5), Seen("noise", "1", 72, 5)];
        _settings.Update(s => s.HiddenServices.Add("noise"));

        await _service.CheckAsync([_prod], TestContext.Current.CancellationToken);

        var versions = _service.GetVersions(_prod)!;
        Assert.Equal(["func"], versions.Unversioned);
        Assert.Equal(["api"], versions.Services.Keys);
    }

    [Fact]
    public async Task When_telemetry_cannot_be_read_the_last_verdict_stays_with_the_reason()
    {
        Released();
        await _service.CheckAsync([_prod], TestContext.Current.CancellationToken);
        _telemetry.Measurement = _ => throw new TimeoutException("slow");
        var release = _service.List([_prod])[0];

        var after = await _service.EvaluateAsync(release, _prod, TestContext.Current.CancellationToken);

        Assert.Equal(ReleaseStatus.Degraded, after.Status);
        Assert.Equal("core.timeout", after.Problem!.RuleId);
        Assert.NotNull(after.Metrics);
    }

    [Fact]
    public async Task The_background_check_raises_the_finding_and_clears_it_when_a_fix_takes_over()
    {
        Released();
        var check = new ReleaseWatchCheck(_service);

        var bad = await check.RunAsync(new MonitorContext([_prod], T0), TestContext.Current.CancellationToken);
        _telemetry.Versions = () => [Seen("api", "2", 0.5, 0), Seen("api", "3", 0.1, 500)];
        _telemetry.Measurement = _ => new([new(false, 1000, 1, 200), new(true, 1000, 1, 200)], [], []);
        var good = await check.RunAsync(new MonitorContext([_prod], T0), TestContext.Current.CancellationToken);

        Assert.Equal("release|prod|api|2", Assert.Single(bad.Findings).Key);
        Assert.Empty(good.Findings);
    }

    [Fact]
    public async Task What_went_in_needs_a_repository_and_is_read_once()
    {
        Released();
        await _service.CheckAsync([_prod], TestContext.Current.CancellationToken);
        var release = _service.List([_prod])[0];

        Assert.Contains("Add api's repository", (await _service.LoadChangesAsync(release, false, TestContext.Current.CancellationToken)).NeedsRepository);
        var info = new ServiceInfo { Name = "api", Repository = "https://github.com/x/y" };
        _catalog.Save(info);
        Assert.Contains("isn't one the app can read", (await _service.LoadChangesAsync(release, false, TestContext.Current.CancellationToken)).NeedsRepository);
        info.Repository = "https://ci.example/api";
        _catalog.Save(info);
        var loaded = await _service.LoadChangesAsync(release, false, TestContext.Current.CancellationToken);
        Assert.Equal("1..2", Assert.Single(loaded.Release.Changes!.Commits).Message);

        _ci.Fails = new TimeoutException("slow");
        Assert.Null((await _service.LoadChangesAsync(_service.Get(release.Id)!, false, TestContext.Current.CancellationToken)).Problem);
        var failed = await _service.LoadChangesAsync(_service.Get(release.Id)!, true, TestContext.Current.CancellationToken);
        Assert.Equal("core.timeout", failed.Problem!.RuleId);
        Assert.NotNull(failed.Release.Changes);
    }

    [Fact]
    public async Task Deployments_are_cached_and_say_what_started_them()
    {
        _history.Items.Add(new AppDeployment("func", "Function App", T0.AddHours(-1), true) { Provider = "fake", Author = "pipeline", Build = new("https://ci.example", "p", "1") });
        _history.Items.Add(new AppDeployment("func", "Function App", T0.AddDays(-9), true) { Provider = "fake" });

        var read = await _service.DeploymentsAsync([_prod], T0.AddDays(-7), false, TestContext.Current.CancellationToken);
        await _service.DeploymentsAsync([_prod], T0.AddDays(-14), false, TestContext.Current.CancellationToken);

        var recent = Assert.Single(read.Items);
        Assert.Equal(("prod", 1, 1), (recent.EnvironmentName, _history.Reads, _ci.TriggersAsked));
        Assert.NotNull(recent.StartedBy);
        Assert.DoesNotContain("pipeline", recent.Detail);
        await _service.DeploymentsAsync([_prod], T0.AddDays(-7), true, TestContext.Current.CancellationToken);
        Assert.Equal((2, 1), (_history.Reads, _ci.TriggersAsked));
    }

    [Fact]
    public async Task Builds_that_cannot_be_read_are_one_blind_spot_not_a_failure()
    {
        for (var i = 0; i < 3; i++)
            _history.Items.Add(new AppDeployment("func", "Function App", T0.AddHours(-i), true) { Build = new("https://ci.example", "p", $"{i}") });
        _ci.Fails = new TimeoutException("slow");

        var read = await _service.DeploymentsAsync([_prod], T0.AddDays(-7), false, TestContext.Current.CancellationToken);

        Assert.Equal(3, read.Items.Count);
        Assert.Equal("CI", Assert.Single(read.BlindSpots).Source);
    }

    [Fact]
    public async Task Releases_and_deployments_appear_on_the_timeline_and_charts()
    {
        Released();
        await _service.CheckAsync([_prod], TestContext.Current.CancellationToken);
        _history.Items.Add(new AppDeployment("func", "Function App", T0.AddHours(-1), false) { Url = "portal" });
        var query = new ChangeQuery([_prod], T0.AddHours(-3), T0);
        var changes = new ChangeService([new ReleaseChangeSource(new(_service)), new DeploymentHistoryChangeSource(new(_service)), new NotDeployments()], new ExplanationEngine(CommonRules.All));

        var markers = (await changes.DeploymentsAsync(query, TestContext.Current.CancellationToken)).Changes;

        Assert.Equal(["api 2 deployed (made things worse)", "func deployment failed"], markers.OrderByDescending(m => m.At).Select(m => m.Title));
        Assert.StartsWith("releases/", markers.Single(m => m.Source == "Releases").Href);
        Assert.Empty((await new ReleaseChangeSource(new(_service)).ListChangesAsync(_prod, T0.AddHours(-3), T0.AddHours(-2), TestContext.Current.CancellationToken)).Value);
    }

    /// <summary>Releases are changes, and are spotted from telemetry, which looks up changes: that must not go round in circles.</summary>
    [Fact]
    public void Releases_telemetry_and_changes_compose()
    {
        using var db = LocalDatabase.InMemory();
        var plugins = new PluginCatalog([new LoadedPlugin("releases", "Releases", "", typeof(ReleasesPlugin).Assembly, new ReleasesPlugin(), true)]);
        using var services = new ServiceCollection().AddLogging().AddOpsDashboardCore(db, plugins).BuildServiceProvider();

        Assert.NotNull(services.GetRequiredService<TelemetryService>());
        Assert.Contains(services.GetServices<IMonitorTask>(), t => t is ReleaseWatchCheck);
        Assert.Equal(["Deployment history", "Releases"], services.GetServices<IChangeFeed>().Where(s => s.ReportsDeployments).Select(s => s.Name).Order());
    }

    private sealed class NotDeployments : IChangeFeed
    {
        public string Name => "Slow audit log";

        public Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Not asked for chart markers.");
    }

    [Fact]
    public void The_digest_puts_bad_releases_first_and_says_nothing_without_releases()
    {
        Release R(string service, ReleaseStatus status, bool rollback = false) => new()
        {
            Service = service, Version = "2", PreviousVersion = "1", Status = status, IsRollback = rollback, DetectedAt = T0,
            Regressions = status == ReleaseStatus.Degraded ? [new(Severity.Error, "Slower")] : [],
        };

        var section = ReleasesDigest.Section([R("a", ReleaseStatus.Healthy), R("b", ReleaseStatus.Healthy, true), R("c", ReleaseStatus.Degraded)])!;

        Assert.Equal(["c 2: worse", "b 2 (rollback): healthy", "a 2: healthy"], section.Items.Select(i => i.Title));
        Assert.Equal((true, "3 releases, 1 made things worse, 1 rollback", "Slower"), (section.NeedsAttention, section.Summary, section.Items[0].Detail));
        Assert.Null(ReleasesDigest.Section([]));
    }
}

public class ReleaseErrorRulesTests
{
    private static ReleaseMetrics Metrics(params DependencyChange[] calls) => new(new(1000, 5, 200, 0, 60), new(1000, 60, 220, 0, 60), [], calls);

    private static DependencyChange Http(string host, params string[] codes) => new(host, 50, 0, 40, 20) { Type = "Http", FailedCodes = codes };

    private static DependencyChange Sql(params string[] codes) => new("sql-x.example.net | ordersdb", 50, 0, 40, 20) { Type = "SQL", FailedCodes = codes };

    private static IEnumerable<string> Codes(IEnumerable<KnownError> known) => known.Select(k => k.Code);

    [Fact]
    public void Failing_calls_read_as_their_sql_number_or_http_status()
    {
        Assert.Contains("Error Number:40613", ReleaseErrorRules.DependencyText(Sql("40613")));
        Assert.Contains("HTTP 503", Codes(ErrorInsights.Diagnose(ReleaseErrorRules.DependencyText(Http("api.partner.com", "503"))).Known));
    }

    [Fact]
    public void Cancelled_and_unanswered_calls_are_explained() =>
        Assert.Equal(["Cancelled", "No response"], Codes(ReleaseErrorRules.DependencyKnown(Http("api.partner.com", "Canceled", "0"))));

    [Fact]
    public void An_exception_reads_with_its_location_and_what_a_new_version_gets_wrong()
    {
        var text = ReleaseErrorRules.ExceptionText(new ExceptionChange("System.InvalidOperationException at Payments.Startup.ConfigureServices", 12, 0, true,
            "Unable to resolve service for type 'Payments.IChargeStore' while attempting to activate 'Payments.ChargeController'.", null));

        var d = ReleaseErrorRules.With(ErrorInsights.Diagnose(text), ReleaseErrorRules.Known(text));

        Assert.Equal(("InvalidOperationException", "Startup.ConfigureServices"), (d.ShortType, d.Location));
        Assert.Equal("Missing registration", d.Known[0].Code);
    }

    [Theory]
    [InlineData("System.MissingMethodException: Method not found: 'Void Foo.Bar()'.", "Assembly mismatch")]
    [InlineData("Microsoft.Extensions.Options.OptionsValidationException: DataAnnotation validation failed for 'PaymentOptions'", "Missing setting")]
    public void What_new_versions_get_wrong_is_recognised(string text, string code) => Assert.Contains(code, Codes(ReleaseErrorRules.Known(text)));

    [Fact]
    public void All_new_failures_being_401s_to_one_host_points_at_changed_credentials()
    {
        var s = ReleaseErrorRules.Summarise(Metrics(Http("api.partner.com", "401")))!;

        Assert.Equal(("Credentials changed?", FailureKind.Auth), (s.Known[0].Code, s.Kind));
        Assert.Contains("api.partner.com", s.Known[0].Meaning);
        Assert.Equal("api.partner.com", Assert.Single(s.Dependencies).Host);
    }

    [Fact]
    public void Shared_failures_name_the_common_cause()
    {
        Assert.Equal("Wrong address?", ReleaseErrorRules.Summarise(Metrics(Http("orders.internal", "404")))!.Known[0].Code);
        var schema = ReleaseErrorRules.Summarise(Metrics(Sql("208")), "test")!.Known[0];
        Assert.Equal("Missing migration?", schema.Code);
        Assert.Contains("test", schema.Meaning);
        Assert.Equal("Caller-side network?", ReleaseErrorRules.Summarise(Metrics(Http("a.partner.com", "Canceled"), Http("b.partner.com", "0")))!.Known[0].Code);
        Assert.Equal("The target is failing", ReleaseErrorRules.Summarise(Metrics(Http("a.partner.com", "503")))!.Known[0].Code);
        Assert.Equal("Failing without exceptions", ReleaseErrorRules.Summarise(Metrics())!.Known[0].Code);
    }

    [Fact]
    public void Nothing_in_common_gives_no_summary() =>
        Assert.Null(ReleaseErrorRules.Summarise(new ReleaseMetrics(new(1000, 5, 200, 0, 60), new(1000, 5, 200, 0, 60), [], [])));
}
