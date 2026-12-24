using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Investigation;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Core.Tests;

public class IssueRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 29, 12, 0, 0, TimeSpan.Zero);

    private static IssueSummary Issue(double firstSeenHoursAgo = 200, double lastSeenHoursAgo = 1, string[]? versions = null, long last24h = 20, long prev24h = 18) => new()
    {
        ProblemId = "System.NullReferenceException at Checkout.Apply",
        FirstSeen = Now.AddHours(-firstSeenHoursAgo),
        LastSeen = Now.AddHours(-lastSeenHoursAgo),
        Versions = versions ?? ["1.4.2"],
        Last24h = last24h,
        Previous24h = prev24h,
    };

    private static IssueState Resolved(double hoursAgo, params string[] knownVersions) =>
        new() { Resolution = IssueResolution.Resolved, Changed = Now.AddHours(-hoursAgo), KnownVersions = [.. knownVersions] };

    [Fact]
    public void New_when_first_seen_in_the_last_day() =>
        Assert.Equal(IssueStatus.New, IssueRules.StatusOf(Issue(firstSeenHoursAgo: 5), null, Now));

    [Fact]
    public void Open_when_older_and_untriaged() =>
        Assert.Equal(IssueStatus.Open, IssueRules.StatusOf(Issue(), null, Now));

    [Fact]
    public void Resolved_and_not_seen_since_stays_resolved() =>
        Assert.Equal(IssueStatus.Resolved, IssueRules.StatusOf(Issue(lastSeenHoursAgo: 10), Resolved(5, "1.4.2"), Now));

    [Fact]
    public void Still_happening_on_the_old_version_is_awaiting_the_fix_not_a_regression()
    {
        var issue = Issue(lastSeenHoursAgo: 1, versions: ["1.4.2"]);
        var state = Resolved(5, "1.4.2");

        Assert.Equal(IssueStatus.Resolved, IssueRules.StatusOf(issue, state, Now));
        Assert.True(IssueRules.AwaitingFix(issue, state));
    }

    [Fact]
    public void Seen_in_a_new_version_after_resolving_is_a_regression()
    {
        var issue = Issue(lastSeenHoursAgo: 1, versions: ["1.4.2", "1.4.3"]);

        Assert.Equal(IssueStatus.Regressed, IssueRules.StatusOf(issue, Resolved(5, "1.4.2"), Now));
    }

    [Fact]
    public void Without_versions_any_occurrence_after_resolving_is_a_regression() =>
        Assert.Equal(IssueStatus.Regressed, IssueRules.StatusOf(Issue(lastSeenHoursAgo: 1, versions: []), Resolved(5), Now));

    [Fact]
    public void Ignored_wins() =>
        Assert.Equal(IssueStatus.Ignored, IssueRules.StatusOf(Issue(firstSeenHoursAgo: 2), new IssueState { Resolution = IssueResolution.Ignored, Changed = Now }, Now));

    [Theory]
    [InlineData(40, 15, true)]
    [InlineData(25, 15, false)]
    [InlineData(6, 0, false)]
    public void Trending_up_means_doubling_and_not_just_a_handful(long last24h, long prev24h, bool expected) =>
        Assert.Equal(expected, IssueRules.IsTrendingUp(Issue(last24h: last24h, prev24h: prev24h)));

    [Fact]
    public void Merges_the_same_issue_from_several_resources()
    {
        var a = Issue(versions: ["1.4.2"]) with { Services = ["Shop"], Total = 10, Trend = [1, 2, 3] };
        var b = Issue(firstSeenHoursAgo: 300, versions: ["1.4.3"]) with { Services = ["Payments"], Total = 5, Trend = [0, 1] };

        var merged = IssueRules.Merge([a, b]);

        Assert.Equal((15L, Now.AddHours(-300)), (merged.Total, merged.FirstSeen));
        Assert.Equal(["Shop", "Payments"], merged.Services);
        Assert.Equal([1L, 3L, 3L], merged.Trend);
    }
}

public class CallAnalyzerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 29, 10, 0, 0, TimeSpan.Zero);

    private static CallRecord Request(string id = "r1", bool failed = true, string code = "500", string parent = "") => new()
    {
        Timestamp = T0, ItemType = "request", Name = "POST /api/checkout", Id = id, ParentId = parent, Failed = failed, ResultCode = code,
        Role = "Shop", Duration = TimeSpan.FromSeconds(31),
    };

    private static CallRecord Dependency(string id, string parent, bool failed, double ms, string name = "SQL: orders-db", string target = "orders-db", string role = "Shop", int offsetMs = 10) => new()
    {
        Timestamp = T0.AddMilliseconds(offsetMs), ItemType = "dependency", Name = name, Target = target, Id = id, ParentId = parent, Failed = failed,
        Role = role, Duration = TimeSpan.FromMilliseconds(ms), Detail = "SELECT * FROM Orders",
    };

    private static CallRecord Exception(string parent, int offsetMs = 50) => new()
    {
        Timestamp = T0.AddMilliseconds(offsetMs), ItemType = "exception", Name = "System.TimeoutException", ParentId = parent, Failed = true,
        Role = "Shop", ProblemId = "System.TimeoutException at Shop.Checkout", Detail = "Execution Timeout Expired",
    };

    [Fact]
    public void Root_cause_is_the_failed_dependency_rather_than_the_exception_it_caused()
    {
        var sql = Dependency("d1", "r1", failed: true, ms: 30_000);
        var calls = new[] { Request(), sql, Exception("r1") };

        Assert.Same(sql, CallAnalyzer.FindRootCause(calls));
    }

    [Fact]
    public void Root_cause_follows_the_failure_down_into_another_service()
    {
        // Shop → (failed HTTP call) → Payments request (failed) → failed SQL call in Payments.
        var http = Dependency("d1", "r1", failed: true, ms: 900, name: "POST /pay", target: "payments-api", offsetMs: 5);
        var downstream = Request(id: "r2", parent: "d1") with { Role = "Payments", Name = "POST /pay", Timestamp = T0.AddMilliseconds(8) };
        var sql = Dependency("d2", "r2", failed: true, ms: 800, role: "Payments", offsetMs: 20);
        var calls = new[] { Request(), http, downstream, sql };

        Assert.Same(sql, CallAnalyzer.FindRootCause(calls));
    }

    [Fact]
    public void No_root_cause_when_nothing_failed() =>
        Assert.Null(CallAnalyzer.FindRootCause([Request(failed: false, code: "200"), Dependency("d1", "r1", failed: false, ms: 20)]));

    [Fact]
    public void Flags_calls_much_slower_than_their_baseline_and_ignores_normal_ones()
    {
        var slow = Dependency("d1", "r1", failed: false, ms: 4_000);
        var normal = Dependency("d2", "r1", failed: false, ms: 300, name: "GET cache", target: "redis");
        var baselines = new[]
        {
            new CallBaseline("dependency", "Shop", "SQL: orders-db", "orders-db", 5_000, 40, 250, 0.1),
            new CallBaseline("dependency", "Shop", "GET cache", "redis", 5_000, 100, 280, 0),
        }.ToDictionary(b => b.Key);

        var flagged = CallAnalyzer.SlowCalls([slow, normal], baselines).Select(x => x.Call).ToList();

        Assert.Equal([slow], flagged);
    }

    [Fact]
    public void Ignores_baselines_with_too_few_calls_to_trust()
    {
        var call = Dependency("d1", "r1", failed: false, ms: 4_000);
        var baselines = new[] { new CallBaseline("dependency", "Shop", "SQL: orders-db", "orders-db", 5, 40, 250, 0) }.ToDictionary(b => b.Key);

        Assert.Empty(CallAnalyzer.SlowCalls([call], baselines));
    }

    [Fact]
    public void Analysis_reports_origin_timeout_spread_newness_and_changes()
    {
        var sql = Dependency("d1", "r1", failed: true, ms: 30_050);
        var calls = new[] { Request(), sql, Exception("r1") };
        var spread = new BlastRadius("failed SQL: orders-db", 140, 120, 45, 150, T0.AddHours(-2));
        var changes = new[] { new ChangeEvent(T0.AddHours(-3), "orders-db: sku changed", ChangeKind.Infrastructure, "test") { Actor = "jo@contoso.com" } };

        var (clues, root, summary) = CallAnalyzer.Analyze(calls, new Dictionary<string, CallBaseline>(), spread, changes);

        Assert.Same(sql, root);
        var origin = Assert.Single(clues, c => c.Kind == ClueKind.RootCause);
        Assert.Contains("orders-db", origin.Title);
        Assert.Contains("30 s timeout", origin.Detail);
        Assert.Contains(clues, c => c.Kind == ClueKind.Exception && c.Title.Contains("TimeoutException"));
        Assert.Contains(clues, c => c.Kind == ClueKind.Spread && c.Severity == Severity.Error);
        Assert.Contains(clues, c => c.Kind == ClueKind.New);
        Assert.Contains(clues, c => c.Kind == ClueKind.Change && c.Detail!.Contains("sku changed"));
        Assert.StartsWith("POST /api/checkout failed (500)", summary);
        Assert.Contains("120 operations and 45 users", summary);
    }

    [Fact]
    public void Analysis_says_when_a_failure_is_isolated()
    {
        var calls = new[] { Request(), Dependency("d1", "r1", failed: true, ms: 50) };
        var spread = new BlastRadius("x", 1, 1, 1, 30, T0.AddDays(-6));

        var (clues, _, summary) = CallAnalyzer.Analyze(calls, new Dictionary<string, CallBaseline>(), spread, []);

        Assert.Contains(clues, c => c.Kind == ClueKind.Spread && c.Severity == Severity.Info);
        Assert.DoesNotContain(clues, c => c.Kind == ClueKind.New);
        Assert.Contains("No other operations failed this way", summary);
    }

    [Fact]
    public void Markdown_export_includes_summary_notes_findings_and_calls()
    {
        var sql = Dependency("d1", "r1", failed: true, ms: 30_000);
        var calls = new[] { Request(), sql };
        var (clues, root, summary) = CallAnalyzer.Analyze(calls, new Dictionary<string, CallBaseline>(), null, []);
        var report = new InvestigationReport { Environment = "prod", OperationId = "op1", Calls = calls, Clues = clues, RootCause = root, Summary = summary };

        var md = InvestigationMarkdown.Build(report, "jane@contoso.com", "Told the customer to retry.");

        Assert.Contains("# Investigation: POST /api/checkout", md);
        Assert.Contains("**Reported:** jane@contoso.com", md);
        Assert.Contains("Told the customer to retry.", md);
        Assert.Contains("⚠ likely origin", md);
    }
}

public class InvestigationEvidenceTests
{
    [Fact]
    public void Evidence_from_other_plugins_becomes_clues_and_is_mentioned_in_the_summary()
    {
        var t0 = new DateTimeOffset(2026, 10, 29, 10, 0, 0, TimeSpan.Zero);
        var calls = new[]
        {
            new CallRecord { Timestamp = t0, ItemType = "request", Name = "POST /pay", Id = "r1", Failed = true, ResultCode = "502", Role = "Payments", Instance = "payments-7d9f8c6b5-a1" },
        };
        var evidence = new[] { new InvestigationEvidence(Severity.Error, "Pod payments-7d9f8c6b5-a1 was OOMKilled at 10:00:31") };

        var (clues, _, summary) = CallAnalyzer.Analyze(calls, new Dictionary<string, CallBaseline>(), null, [], evidence);

        Assert.Contains(clues, c => c.Kind == ClueKind.Infrastructure && c.Severity == Severity.Error);
        Assert.EndsWith("Infrastructure: Pod payments-7d9f8c6b5-a1 was OOMKilled at 10:00:31.", summary);
    }
}

public class PerformanceRulesTests
{
    private static PerfGroup Dep(PerfStats? recent, PerfStats? baseline, string role = "orders-api", string type = "SQL", string target = "sql-x.database.windows.net") => new()
    {
        Kind = PerfKind.Dependency,
        Role = role,
        Type = type,
        Target = target,
        Recent = recent,
        Baseline = baseline,
    };

    private static PerfStats Stats(long count, double p50, double p95, long failed = 0) => new(count, p50, p95, failed);

    [Fact]
    public void Pivot_puts_recent_and_base_rows_of_a_group_side_by_side()
    {
        var groups = PerformanceRules.Pivot(
        [
            new PerfRow("recent", PerfKind.Dependency, "api", "SQL", "db.net", 200, 50, 900, 2),
            new PerfRow("base", PerfKind.Dependency, "api", "SQL", "db.net", 1400, 40, 300, 1),
            new PerfRow("recent", PerfKind.Request, "api", "", "GET /x", 80, 10, 20, 0),
        ]);

        Assert.Equal(2, groups.Count);
        var sql = Assert.Single(groups, g => g.Kind == PerfKind.Dependency);
        Assert.Equal(Stats(200, 50, 900, 2), sql.Recent);
        Assert.Equal(Stats(1400, 40, 300, 1), sql.Baseline);
        var request = Assert.Single(groups, g => g.Kind == PerfKind.Request);
        Assert.Null(request.Baseline);
    }

    [Fact]
    public void Pivot_keeps_the_busiest_when_two_resources_report_the_same_group()
    {
        var groups = PerformanceRules.Pivot(
        [
            new PerfRow("recent", PerfKind.Request, "api", "", "GET /x", 10, 10, 20, 0, "/res/a"),
            new PerfRow("recent", PerfKind.Request, "api", "", "GET /x", 500, 30, 60, 0, "/res/b"),
            new PerfRow("base", PerfKind.Request, "api", "", "GET /x", 3000, 30, 60, 0, "/res/b"),
        ]);

        var group = Assert.Single(groups);
        Assert.Equal("/res/b", group.ResourceId);
        Assert.Equal(500, group.Recent!.Count);
    }

    [Fact]
    public void Not_enough_recent_calls_is_not_judged() =>
        Assert.Null(PerformanceRules.Evaluate(Dep(Stats(49, 100, 2000), Stats(1000, 100, 400))));

    [Fact]
    public void Not_enough_baseline_calls_is_not_judged() =>
        Assert.Null(PerformanceRules.Evaluate(Dep(Stats(500, 100, 2000), Stats(99, 100, 400))));

    [Fact]
    public void Missing_either_window_is_not_judged()
    {
        Assert.Null(PerformanceRules.Evaluate(Dep(null, Stats(1000, 100, 400))));
        Assert.Null(PerformanceRules.Evaluate(Dep(Stats(500, 100, 2000), null)));
    }

    [Fact]
    public void A_big_ratio_on_a_tiny_duration_does_not_count() =>
        // 4 ms → 40 ms is 10× but only +36 ms.
        Assert.Null(PerformanceRules.Evaluate(Dep(Stats(500, 2, 40), Stats(1000, 1, 4))));

    [Fact]
    public void A_big_increase_on_a_small_ratio_does_not_count() =>
        // 2 s → 2.8 s is +800 ms but only 1.4×.
        Assert.Null(PerformanceRules.Evaluate(Dep(Stats(500, 100, 2800), Stats(1000, 100, 2000))));

    [Fact]
    public void Half_as_slow_again_and_100_ms_more_is_a_warning()
    {
        var s = PerformanceRules.Evaluate(Dep(Stats(500, 100, 300), Stats(1000, 100, 200)));

        Assert.NotNull(s);
        Assert.Equal(Severity.Warning, s.Severity);
        Assert.Equal("P95", s.Metric);
        Assert.Equal(1.5, s.Ratio, 3);
        Assert.Equal(100, s.IncreaseMs, 3);
    }

    [Fact]
    public void Three_times_and_500_ms_more_is_an_error() =>
        Assert.Equal(Severity.Error, PerformanceRules.Evaluate(Dep(Stats(500, 100, 1500), Stats(1000, 100, 500)))!.Severity);

    [Fact]
    public void Three_times_but_under_500_ms_more_stays_a_warning() =>
        Assert.Equal(Severity.Warning, PerformanceRules.Evaluate(Dep(Stats(500, 100, 600), Stats(1000, 100, 200)))!.Severity);

    [Fact]
    public void A_slower_median_alone_counts_and_leads()
    {
        var s = PerformanceRules.Evaluate(Dep(Stats(500, 400, 900), Stats(1000, 200, 850)));

        Assert.NotNull(s);
        Assert.Equal("P50", s.Metric);
        Assert.StartsWith("Calls from orders-api to SQL sql-x.database.windows.net: P50 400 ms, up from 200 ms", s.Explanation);
    }

    [Fact]
    public void A_zero_ms_baseline_does_not_divide_by_zero()
    {
        var s = PerformanceRules.Evaluate(Dep(Stats(500, 0, 300), Stats(1000, 0, 0)));

        Assert.NotNull(s);
        Assert.Equal(300, s.Ratio, 3);
    }

    [Fact]
    public void Thresholds_can_be_changed()
    {
        var group = Dep(Stats(30, 100, 300), Stats(60, 100, 200));
        var options = new PerformanceOptions { MinRecentCalls = 20, MinBaselineCalls = 50, Ratio = 1.4, MinIncreaseMs = 50 };

        Assert.Null(PerformanceRules.Evaluate(group));
        Assert.NotNull(PerformanceRules.Evaluate(group, options));
    }

    [Fact]
    public void Explanation_says_what_got_slower_by_how_much_in_plain_english()
    {
        var s = PerformanceRules.Evaluate(Dep(Stats(12_400, 100, 1900), Stats(80_000, 90, 420)))!;

        Assert.Equal(
            "Calls from orders-api to SQL sql-x.database.windows.net: P95 1.9 s, up from 420 ms over the last 7 days (4.5×), 12,400 calls in the last 24 hours.",
            s.Explanation);
        Assert.Equal(Severity.Error, s.Severity);
    }

    [Fact]
    public void Explanation_for_a_request_names_the_operation_and_mentions_the_other_percentile_and_failures()
    {
        var group = new PerfGroup
        {
            Kind = PerfKind.Request,
            Role = "orders-api",
            Target = "GET /api/orders",
            Recent = Stats(1000, 600, 2000, 50),
            Baseline = Stats(10_000, 200, 800, 50),
        };

        var s = PerformanceRules.Evaluate(group)!;

        Assert.Equal("P50", s.Metric); // 3× beats 2.5×
        Assert.Equal(
            "Requests to orders-api GET /api/orders: P50 600 ms, up from 200 ms over the last 7 days (3.0×), 1,000 calls in the last 24 hours. " +
            "P95 is up too: 800 ms → 2.0 s. Failures are up too: 5%, from 0.5%.",
            s.Explanation);
    }

    [Fact]
    public void Small_failure_rate_changes_are_not_mentioned()
    {
        Assert.Null(PerformanceRules.FailureNote(Stats(1000, 0, 0, 10), Stats(1000, 0, 0, 15))); // 1% → 1.5%: under a point
        Assert.Null(PerformanceRules.FailureNote(Stats(1000, 0, 0, 100), Stats(1000, 0, 0, 120))); // 10% → 12%: not half as much again
        Assert.Equal("Failures are down: 1%, from 10%.", PerformanceRules.FailureNote(Stats(1000, 0, 0, 100), Stats(1000, 0, 0, 10)));
    }

    [Fact]
    public void Failure_rate_change_is_in_points()
    {
        var s = PerformanceRules.Evaluate(Dep(Stats(1000, 100, 1000, 30), Stats(1000, 100, 200, 10)))!;

        Assert.Equal(2, s.FailureRateChange, 3);
    }

    [Fact]
    public void Find_sorts_worst_first()
    {
        var warning = Dep(Stats(500, 100, 300), Stats(1000, 100, 200), target: "a.net");
        var error = Dep(Stats(500, 100, 2000), Stats(1000, 100, 400), target: "b.net");
        var bigWarning = Dep(Stats(500, 100, 500), Stats(1000, 100, 200), target: "c.net");
        var fine = Dep(Stats(500, 100, 200), Stats(1000, 100, 200), target: "d.net");

        var found = PerformanceRules.Find([warning, error, bigWarning, fine]);

        Assert.Equal(new[] { "b.net", "c.net", "a.net" }, found.Select(s => s.Group.Target));
    }

    [Fact]
    public void Fingerprint_and_link_identify_the_group()
    {
        var s = PerformanceRules.Evaluate(Dep(Stats(500, 100, 2000), Stats(1000, 100, 400), target: "sql-x.database.windows.net | ordersdb"))!;

        Assert.Equal("perf|prod|orders-api|dependency|sql-x.database.windows.net | ordersdb", PerformanceRules.Fingerprint("prod", s));
        Assert.Equal("/performance?env=prod&kind=dependency&role=orders-api&type=SQL&target=sql-x.database.windows.net%20%7C%20ordersdb", PerformanceRules.Href("prod", s.Group));
    }

    [Fact]
    public void Hint_matches_the_kind_of_dependency()
    {
        Assert.Contains("DTU", PerformanceRules.Hint(PerformanceRules.Evaluate(Dep(Stats(500, 100, 2000), Stats(1000, 100, 400)))!));
        Assert.Contains("throttling", PerformanceRules.Hint(PerformanceRules.Evaluate(Dep(Stats(500, 100, 2000), Stats(1000, 100, 400), type: "Azure blob", target: "st.blob.core.windows.net"))!));
    }

    [Theory]
    [InlineData(0, "0 ms")]
    [InlineData(420.4, "420 ms")]
    [InlineData(999.4, "999 ms")]
    [InlineData(1900, "1.9 s")]
    [InlineData(12_300, "12 s")]
    [InlineData(150_000, "2.5 min")]
    public void Durations_read_naturally(double ms, string expected) => Assert.Equal(expected, PerformanceRules.Ms(ms));

    [Theory]
    [InlineData(4.52, "4.5×")]
    [InlineData(12.3, "12×")]
    public void Ratios_read_naturally(double ratio, string expected) => Assert.Equal(expected, PerformanceRules.Times(ratio));

    [Theory]
    [InlineData(0, "0%")]
    [InlineData(0.0312, "3.1%")]
    [InlineData(0.0004, "0.04%")]
    public void Rates_read_naturally(double rate, string expected) => Assert.Equal(expected, PerformanceRules.Percent(rate));
}

public class StrayTelemetryTests
{
    private static readonly HashSet<string> None = new(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void First_check_only_records_but_still_flags_unnamed_and_local_apps()
    {
        var found = StrayTelemetryRules.Find(
            [new("orders-api", 100, "aks-node-1"), new("unknown_service:dotnet", 40, "LAPTOP-JO")],
            [new("unknown_service:dotnet", 12, "LAPTOP-JO", "127.0.0.1:50909")],
            known: null, None, None, "dev", strict: false);

        Assert.Equal([StrayKind.Unnamed, StrayKind.Localhost], found.Select(f => f.Kind));
        Assert.All(found, f => Assert.Equal(Severity.Warning, f.Severity));
        Assert.Contains("127.0.0.1:50909", found[1].Detail);
    }

    [Fact]
    public void A_new_name_is_flagged_once_unless_catalogued_or_hidden()
    {
        HashSet<string> known = new(["orders-api"], StringComparer.OrdinalIgnoreCase);
        TelemetryRole[] roles = [new("orders-api", 1, ""), new("payments-api", 1, ""), new("billing", 1, ""), new("noisy-host", 1, "")];

        var found = StrayTelemetryRules.Find(roles, [], known, new HashSet<string>(["billing"]), new HashSet<string>(["noisy-host"]), "prod", strict: true);

        var stray = Assert.Single(found);
        Assert.Equal(("payments-api", StrayKind.NewService, Severity.Warning), (stray.Service, stray.Kind, stray.Severity));
    }
}

public class SloTests
{
    private static SloCounts C(double total, double failed = 0, double slow = 0) => new(total, failed, slow);

    private static ServiceTarget Target => new() { AvailabilityPercent = 99.5, LatencyMs = 500, LatencyPercent = 95, WindowDays = 30 };

    [Fact]
    public void Healthy_traffic_is_on_track_with_most_of_the_budget_left()
    {
        // 0.1% failing against a 0.5% allowance: a fifth of the budget used, burning 0.2×.
        var w = new SloWindows(C(100, 0.1), C(600, 0.6), C(1_200, 1.2), C(7_200, 7.2), C(864_000, 864));

        var availability = SloRules.Judge("orders", "prod", Target, w).Single(s => s.Kind == SloKind.Availability);

        Assert.Equal(SloState.Ok, availability.State);
        Assert.Equal(80, availability.BudgetLeftPercent);
        Assert.Equal(0.2, availability.Burn1h);
        Assert.Null(SloRules.Problem(availability, 30));
    }

    [Fact]
    public void A_sudden_outage_is_a_fast_burn_and_says_when_the_budget_runs_out()
    {
        // 10% failing in the last hour (20× the allowance), budget mostly intact.
        var w = new SloWindows(C(100, 10), C(600, 60), C(1_200, 120), C(7_200, 130), C(864_000, 500));

        var s = SloRules.Judge("orders", "prod", Target, w).Single(x => x.Kind == SloKind.Availability);

        Assert.Equal(SloState.FastBurn, s.State);
        Assert.Equal(20, s.Burn1h);
        Assert.NotNull(s.ExhaustedIn);
        Assert.Equal(Severity.Error, SloRules.Problem(s, 30)!.Value.Severity);
    }

    [Fact]
    public void A_steady_leak_is_a_slow_burn_and_a_spent_budget_is_missed()
    {
        var leak = SloRules.Judge("orders", "prod", Target, new SloWindows(C(100, 0.2), C(600, 21), C(1_200, 40), C(7_200, 250), C(864_000, 2_000)))
            .Single(x => x.Kind == SloKind.Availability);
        var spent = SloRules.Judge("orders", "prod", Target, new SloWindows(C(100), C(600), C(1_200), C(7_200), C(864_000, 5_000)))
            .Single(x => x.Kind == SloKind.Availability);

        Assert.Equal(SloState.SlowBurn, leak.State);
        Assert.Equal(Severity.Warning, SloRules.Problem(leak, 30)!.Value.Severity);
        Assert.Equal(SloState.Exhausted, spent.State);
    }

    [Fact]
    public void Latency_is_judged_from_slow_requests_and_too_little_traffic_is_no_data()
    {
        var slow = SloRules.Judge("orders", "prod", Target, new SloWindows(C(100, 0, 95), C(600, 0, 560), C(1_200, 0, 1_100), C(7_200, 0, 1_500), C(864_000, 0, 10_000)))
            .Single(x => x.Kind == SloKind.Latency);
        var quiet = SloRules.Judge("orders", "dev", Target, new SloWindows(C(0), C(1), C(2), C(5), C(20))).First();

        Assert.Equal(SloState.FastBurn, slow.State);
        Assert.Equal(SloState.NoData, quiet.State);
    }
}

public class StrayTelemetryNamesTests
{
    [Theory]
    [InlineData("unknown_service:dotnet", true)]
    [InlineData("Unknown_Service", true)]
    [InlineData("orders-api", false)]
    public void Spots_services_without_a_name(string name, bool unnamed) => Assert.Equal(unnamed, StrayTelemetryRules.IsUnnamed(name));
}
