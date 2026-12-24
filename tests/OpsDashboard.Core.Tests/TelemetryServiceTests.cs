using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Investigation;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Releases;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Core.Telemetry;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

internal sealed class FakeTelemetry(string provider) : ITelemetryProvider
{
    public Func<IReadOnlyList<IssueSummary>> Issues { get; init; } = () => [];
    public Func<IReadOnlyList<CallRecord>> Calls { get; init; } = () => [];
    public Func<BlastRadius?> Spread { get; init; } = () => null;
    public Func<IReadOnlyList<SloRequest>, IReadOnlyDictionary<string, SloWindows>> Slo { get; init; } = _ => new Dictionary<string, SloWindows>();
    public Func<IReadOnlyList<PerfRow>> Perf { get; init; } = () => [];
    public Func<IReadOnlyList<VersionObservation>> Versions { get; set; } = () => [];
    public Func<ReleaseWindow, ReleaseMeasurement> Measurement { get; set; } = _ => ReleaseMeasurement.Empty;

    public string Provider => provider;

    public string SourceName => $"{provider} telemetry";

    public Task<ProviderResult<IReadOnlyList<IssueSummary>>> GetIssuesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) => Wrap(Issues);

    public Task<ProviderResult<IReadOnlyList<OperationMatch>>> FindOperationsAsync(IReadOnlyList<CloudScope> scopes, OperationSearch search, CancellationToken cancellationToken) =>
        Wrap<IReadOnlyList<OperationMatch>>(() => []);

    public Task<ProviderResult<IReadOnlyList<CallRecord>>> GetCallsAsync(IReadOnlyList<CloudScope> scopes, string operationId, DateTimeOffset? around, CancellationToken cancellationToken) =>
        Wrap(Calls);

    public Task<ProviderResult<IReadOnlyList<CallBaseline>>> GetBaselinesAsync(IReadOnlyList<CloudScope> scopes, IReadOnlyList<CallRecord> calls, CancellationToken cancellationToken) =>
        Wrap<IReadOnlyList<CallBaseline>>(() => []);

    public Task<ProviderResult<BlastRadius?>> GetBlastRadiusAsync(IReadOnlyList<CloudScope> scopes, CallRecord rootCause, CancellationToken cancellationToken) => Wrap(Spread);

    public Task<ProviderResult<IReadOnlyList<PerfRow>>> GetPerformanceAsync(IReadOnlyList<CloudScope> scopes, long minimumCalls, CancellationToken cancellationToken) => Wrap(Perf);

    public Task<ProviderResult<IReadOnlyList<SlowCall>>> GetSlowestAsync(IReadOnlyList<CloudScope> scopes, PerfGroup group, CancellationToken cancellationToken) =>
        Wrap<IReadOnlyList<SlowCall>>(() => []);

    public Task<ProviderResult<IReadOnlyDictionary<string, SloWindows>>> GetSloWindowsAsync(IReadOnlyList<CloudScope> scopes, IReadOnlyList<SloRequest> services, CancellationToken cancellationToken) =>
        Wrap(() => Slo(services));

    public Task<ProviderResult<TelemetryInventory>> GetRecentServicesAsync(IReadOnlyList<CloudScope> scopes, TimeSpan window, CancellationToken cancellationToken) =>
        Wrap(() => new TelemetryInventory([], []));

    public Task<ProviderResult<IReadOnlyList<VersionObservation>>> GetVersionsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan lookback, CancellationToken cancellationToken) => Wrap(Versions);

    public Task<ProviderResult<ReleaseMeasurement>> GetReleaseMeasurementAsync(IReadOnlyList<CloudScope> scopes, ReleaseWindow window, CancellationToken cancellationToken) =>
        Wrap(() => Measurement(window));

    private static Task<ProviderResult<T>> Wrap<T>(Func<T> value)
    {
        try
        {
            return Task.FromResult(new ProviderResult<T>(value(), []) { Commands = ["see it"] });
        }
        catch (Exception ex)
        {
            return Task.FromException<ProviderResult<T>>(ex);
        }
    }
}

public sealed class TelemetryServiceTests : IDisposable
{
    private static readonly ExplanationEngine Explanations = new(CommonRules.All);
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    private sealed class Changes(params ChangeEvent[] changes) : IChangeFeed
    {
        public string Name => "Changes";

        public Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<ChangeEvent>>(changes, []));
    }

    private sealed class Evidence(Func<InvestigationScope, IReadOnlyList<InvestigationEvidence>> evidence, string name = "Kubernetes") : IInvestigationContributor
    {
        public string Name => name;

        public InvestigationScope? Seen { get; private set; }

        public Task<IReadOnlyList<InvestigationEvidence>> GetEvidenceAsync(InvestigationScope scope, CancellationToken cancellationToken)
        {
            Seen = scope;
            return Task.FromResult(evidence(scope));
        }
    }

    private SettingsService Settings { get; set; } = null!;

    private ServiceCatalogService Catalog { get; set; } = null!;

    private TelemetryService Service(IEnumerable<ITelemetryProvider> providers, IEnumerable<IChangeFeed>? changes = null, IEnumerable<IInvestigationContributor>? contributors = null)
    {
        Settings = new SettingsService(new SettingsStore(_db));
        Catalog = new ServiceCatalogService(Settings);
        return new TelemetryService(providers, new ChangeService(changes ?? [], Explanations), contributors ?? [], Catalog,
            new DocumentStore(_db), Explanations, new ManualTime(T0));
    }

    private static IssueSummary Issue(string problemId, long last24h, params string[] services) => new()
    {
        ProblemId = problemId, Last24h = last24h, Total = last24h, Services = services, FirstSeen = T0.AddDays(-3), LastSeen = T0.AddMinutes(-5),
    };

    [Fact]
    public async Task Issues_from_every_covering_provider_are_merged_and_a_failing_one_is_a_blind_spot()
    {
        var service = Service(
        [
            new FakeTelemetry("fake") { Issues = () => [Issue("NullRef at A", 5, "orders"), Issue("Timeout at B", 50, "orders")] },
            new FakeTelemetry("other") { Issues = () => [Issue("NullRef at A", 7, "billing")] },
            new FakeTelemetry("broken") { Issues = () => throw new TimeoutException("slow") },
            new FakeTelemetry("elsewhere") { Issues = () => throw new InvalidOperationException("never asked: no scopes") },
        ]);
        var env = Env("prod", Scope("s1"), Scope("s2", "other"), Scope("s3", "broken"));

        var result = await service.GetIssuesAsync(env, CancellationToken.None);

        Assert.Equal(["Timeout at B", "NullRef at A"], result.Value.Select(i => i.ProblemId));
        var merged = result.Value[1];
        Assert.Equal(12L, merged.Last24h);
        Assert.Equal(["orders", "billing"], merged.Services);
        var gap = Assert.Single(result.BlindSpots);
        Assert.Equal(("broken telemetry", "core.timeout"), (gap.Source, gap.Explanation!.RuleId));
        Assert.Equal(["see it", "see it"], result.Commands);
    }

    [Fact]
    public async Task An_environment_no_telemetry_provider_covers_says_so()
    {
        var service = Service([new FakeTelemetry("fake")]);
        var env = Env("prod", Scope("s1", "aws"));

        var result = await service.GetIssuesAsync(env, CancellationToken.None);

        Assert.False(service.Covers(env));
        Assert.Contains("None of prod's scopes", Assert.Single(result.BlindSpots).Reason);
    }

    [Fact]
    public void Issue_decisions_are_kept_per_environment_and_resolving_remembers_the_versions()
    {
        var service = Service([new FakeTelemetry("fake")]);
        var prod = Env("prod", Scope("s1"));
        var test = Env("test", Scope("s2"));
        var issue = Issue("NullRef at A", 5) with { Versions = ["1.4.2"] };

        service.SetResolution(prod, issue, IssueResolution.Resolved, "fixed in 1.4.3");

        var state = Assert.Single(service.GetIssueStates(prod));
        Assert.Equal("NullRef at A", state.Key);
        Assert.Equal((IssueResolution.Resolved, T0, "1.4.2"), (state.Value.Resolution, state.Value.Changed!.Value, Assert.Single(state.Value.KnownVersions)));
        Assert.Empty(service.GetIssueStates(test));

        service.SetResolution(prod, issue, IssueResolution.Open);
        Assert.Empty(service.GetIssueStates(prod));
    }

    [Fact]
    public async Task Investigation_brings_in_changes_before_and_evidence_from_other_plugins()
    {
        var request = new CallRecord
        {
            Timestamp = T0, ItemType = "request", Name = "POST /pay", Id = "r1", Failed = true, ResultCode = "502",
            Role = "payments", Instance = "payments-7d9f8c6b5-a1", Duration = TimeSpan.FromSeconds(2),
        };
        var kube = new Evidence(_ => [new InvestigationEvidence(Severity.Error, "Pod payments-7d9f8c6b5-a1 was OOMKilled")]);
        var service = Service(
            [new FakeTelemetry("fake") { Calls = () => [request], Spread = () => new BlastRadius("POST /pay returning 502", 40, 30, 12, 60, T0.AddHours(-2)) }],
            [new Changes(new ChangeEvent(T0.AddHours(-1), ChangeKind.Configuration, "payments config changed", "Changes"),
                new ChangeEvent(T0.AddHours(-9), ChangeKind.Configuration, "too early", "Changes"))],
            [kube, new Evidence(_ => throw new TimeoutException("slow"), "Broken")]);

        var report = await service.InvestigateAsync(Env("prod", Scope("s1")), "op1", null, CancellationToken.None);

        Assert.Same(request, report.RootCause);
        Assert.Equal(["payments config changed"], report.Changes.Select(c => c.Title));
        Assert.Contains(report.Clues, c => c.Kind == ClueKind.Infrastructure && c.Severity == Severity.Error);
        Assert.Contains(report.Clues, c => c.Kind == ClueKind.New);
        Assert.Contains("30 operations and 12 users", report.Summary);
        Assert.EndsWith("Infrastructure: Pod payments-7d9f8c6b5-a1 was OOMKilled.", report.Summary);
        Assert.Equal(("Broken", "evidence"), (Assert.Single(report.BlindSpots).Source, report.BlindSpots[0].What));
        Assert.Equal((T0.AddMinutes(-15), T0.AddSeconds(2).AddMinutes(15)), (kube.Seen!.From, kube.Seen.To));
        Assert.Equal(["payments"], kube.Seen.Services);
        Assert.Equal(["payments-7d9f8c6b5-a1"], kube.Seen.Instances);
    }

    [Fact]
    public async Task An_operation_with_no_telemetry_says_it_may_have_been_sampled_out()
    {
        var service = Service([new FakeTelemetry("fake")]);

        var report = await service.InvestigateAsync(Env("prod", Scope("s1")), "op1", null, CancellationToken.None);

        Assert.Empty(report.Calls);
        Assert.Contains("sampled out", report.Summary);
    }

    [Fact]
    public async Task Service_targets_add_up_counts_from_every_provider_and_skip_hidden_services()
    {
        var windows = new SloWindows(new(100, 10, 0), new(600, 60, 0), new(1_200, 120, 0), new(7_200, 130, 0), new(400_000, 250, 0));
        var asked = new List<SloRequest>();
        var service = Service(
        [
            new FakeTelemetry("fake") { Slo = r => { asked.AddRange(r); return new Dictionary<string, SloWindows> { ["orders"] = windows }; } },
            new FakeTelemetry("other") { Slo = _ => new Dictionary<string, SloWindows> { ["ORDERS"] = windows } },
        ]);
        Catalog.Save(new ServiceInfo { Name = "orders", Aliases = ["orders-api"], Target = new ServiceTarget { AvailabilityPercent = 99.5 } });
        Catalog.Save(new ServiceInfo { Name = "noise", Target = new ServiceTarget { AvailabilityPercent = 99 } });
        Settings.Update(s => s.HiddenServices.Add("noise"));
        Catalog.Save(new ServiceInfo { Name = "untargeted" });

        var result = await service.GetSloAsync(Env("prod", Scope("s1"), Scope("s2", "other")), CancellationToken.None);

        var status = Assert.Single(result.Value);
        Assert.Equal(("orders", SloKind.Availability, SloState.FastBurn, 20.0), (status.Service, status.Kind, status.State, status.Burn1h));
        Assert.Equal(99.938, status.AchievedPercent);
        var request = Assert.Single(asked);
        Assert.Equal(["orders", "orders-api"], request.Names);
    }

    [Fact]
    public async Task Slowdowns_are_pivoted_and_judged()
    {
        var service = Service([new FakeTelemetry("fake")
        {
            Perf = () =>
            [
                new PerfRow("recent", PerfKind.Dependency, "api", "SQL", "db.net", 500, 100, 2000, 0),
                new PerfRow("base", PerfKind.Dependency, "api", "SQL", "db.net", 1000, 100, 400, 0),
                new PerfRow("recent", PerfKind.Request, "api", "", "GET /x", 500, 10, 20, 0),
                new PerfRow("base", PerfKind.Request, "api", "", "GET /x", 1000, 10, 20, 0),
            ],
        }]);

        var result = await service.GetPerformanceAsync(Env("prod", Scope("s1")), null, CancellationToken.None);

        Assert.Equal(2, result.Value.Groups.Count);
        var slowdown = Assert.Single(result.Value.Slowdowns);
        Assert.Equal(("db.net", Severity.Error), (slowdown.Group.Target, slowdown.Severity));
    }

    [Fact]
    public void Services_seen_before_are_remembered_per_environment()
    {
        var service = Service([new FakeTelemetry("fake")]);
        var prod = Env("prod", Scope("s1"));

        Assert.Null(service.KnownServices(prod));

        service.RememberServices(prod, ["orders", "billing"]);
        service.RememberServices(prod, ["ORDERS", "payments"]);

        Assert.Equal(["billing", "orders", "payments"], service.KnownServices(prod)!.Order());
        Assert.Null(service.KnownServices(Env("test", Scope("s2"))));
    }

    [Fact]
    public void Saved_investigations_round_trip_newest_first()
    {
        var service = Service([new FakeTelemetry("fake")]);
        var older = new SavedInvestigation { Title = "older", Created = T0.AddDays(-1), Notes = "n1" };
        var newer = new SavedInvestigation { Title = "newer", Created = T0 };

        service.Save(older);
        service.Save(newer);

        Assert.Equal(["newer", "older"], service.SavedInvestigations().Select(i => i.Title));
        Assert.Equal("n1", service.GetSaved(older.Id)!.Notes);

        service.DeleteSaved(older.Id);
        Assert.Null(service.GetSaved(older.Id));
    }
}

public sealed class DocumentStoreTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Documents_are_kept_per_collection_and_found_by_key_prefix()
    {
        var store = new DocumentStore(_db);
        store.Set("a", "prod|x", 1);
        store.Set("a", "prod|y", 2);
        store.Set("a", "test|x", 3);
        store.Set("b", "prod|x", 4);
        store.Set("a", "prod|x", 5);

        Assert.Equal(5, store.Get<int>("a", "prod|x"));
        Assert.Equal(new Dictionary<string, int> { ["prod|x"] = 5, ["prod|y"] = 2 }, store.WithPrefix<int>("a", "prod|"));

        store.Delete("a", "prod|x");
        Assert.Equal(0, store.Get<int>("a", "prod|x"));
        Assert.Equal(4, store.Get<int>("b", "prod|x"));
    }
}
