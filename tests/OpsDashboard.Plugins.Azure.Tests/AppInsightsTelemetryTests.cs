using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Plugins.Azure.Tests;

public class AppInsightsTelemetryTests
{
    private static LogRow Row(params (string Column, object? Value)[] values) =>
        new(values.ToDictionary(v => v.Column, v => v.Value));

    [Fact]
    public void Performance_rows_read_int_long_double_and_text_columns_alike()
    {
        var recent = Row(("period", "recent"), ("role", "api"), ("type", "HTTP"), ("target", "svc.net"), ("n", 120), ("p50", 12.5), ("p95", 300L), ("failed", 3));
        var base_ = Row(("period", "base"), ("role", "api"), ("type", "HTTP"), ("target", "svc.net"), ("n", 900L), ("p50", 10), ("p95", "250.25"), ("failed", 0L));

        Assert.Equal(new PerfRow("recent", PerfKind.Dependency, "api", "HTTP", "svc.net", 120, 12.5, 300, 3, "/res/a"),
            AppInsightsTelemetry.ToPerfRow(recent, PerfKind.Dependency, "/res/a"));
        Assert.Equal(new PerfRow("base", PerfKind.Dependency, "api", "HTTP", "svc.net", 900, 10, 250.25, 0, "/res/a"),
            AppInsightsTelemetry.ToPerfRow(base_, PerfKind.Dependency, "/res/a"));
    }

    [Fact]
    public void Request_rows_take_the_operation_name_as_the_target()
    {
        var row = Row(("period", "recent"), ("role", "api"), ("name", "GET /x"), ("n", 10L), ("p50", 1.0), ("p95", 2.0), ("failed", 0L));

        var perf = AppInsightsTelemetry.ToPerfRow(row, PerfKind.Request);

        Assert.Equal(("", "GET /x"), (perf.Type, perf.Target));
    }

    [Fact]
    public void Issues_read_dynamic_arrays_in_any_shape_and_fall_back_to_any_operation()
    {
        var at = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);
        var row = Row(("problemId", "NullRef at A"), ("type", "System.NullReferenceException"), ("services", BinaryData.FromString("[\"orders\",\"billing\"]")),
            ("versions", "[\"1.4.2\"]"), ("trend", BinaryData.FromString("[0,3,5]")), ("total", 8L), ("last24h", 5L), ("prev24h", 3L), ("users", 2L),
            ("firstSeen", at.AddDays(-2)), ("lastSeen", at), ("sampleOp", ""), ("anyOp", "op9"));

        var issue = AppInsightsTelemetry.ToIssue(row, "/res/a");

        Assert.Equal(["orders", "billing"], issue.Services);
        Assert.Equal(["1.4.2"], issue.Versions);
        Assert.Equal([0L, 3L, 5L], issue.Trend);
        Assert.Equal((at.AddDays(-2), at, "op9", "/res/a"), (issue.FirstSeen, issue.LastSeen, issue.SampleOperationId, issue.SourceId));
    }

    [Fact]
    public void Calls_keep_millisecond_timing_and_mark_exceptions_and_failures()
    {
        var at = new DateTimeOffset(2026, 11, 1, 9, 0, 0, 123, TimeSpan.Zero);
        var dependency = AppInsightsTelemetry.ToCall(Row(("timestamp", at), ("itemType", "dependency"), ("name", "SQL: db"), ("duration", 31.5),
            ("success", false), ("type", "SQL"), ("severityLevel", null)));
        var exception = AppInsightsTelemetry.ToCall(Row(("timestamp", at), ("itemType", "exception"), ("success", null), ("type", "System.TimeoutException")));
        var trace = AppInsightsTelemetry.ToCall(Row(("itemType", "trace"), ("severityLevel", 3)));

        Assert.Equal((at, TimeSpan.FromMilliseconds(31.5), true, "SQL"), (dependency.Timestamp, dependency.Duration, dependency.Failed, dependency.DependencyType));
        Assert.Null(dependency.SeverityLevel);
        Assert.True(exception.Failed);
        Assert.Equal("", exception.DependencyType);
        Assert.True(trace.IsErrorLog);
    }

    [Fact]
    public void Failure_signature_targets_the_right_table_and_quotes_values()
    {
        var exception = new CallRecord { ItemType = "exception", ProblemId = "System.TimeoutException at Shop.Checkout" };
        var dependency = new CallRecord { ItemType = "dependency", Name = "SQL: orders-db", Target = "o'brien-db", Failed = true };

        Assert.Equal("exceptions", AppInsightsTelemetry.SignatureOf(exception)!.Table);
        var signature = AppInsightsTelemetry.SignatureOf(dependency)!;
        Assert.Equal("dependencies", signature.Table);
        Assert.Contains(@"target == 'o\'brien-db'", signature.Filter);
        Assert.Null(AppInsightsTelemetry.SignatureOf(new CallRecord { ItemType = "trace" }));
    }

    [Fact]
    public void A_resource_that_never_saw_the_failure_adds_nothing_to_the_spread()
    {
        var signature = new FailureSignature("requests", "x", "POST /pay returning 502");

        Assert.Null(AppInsightsTelemetry.ToBlastRadius(signature, Row(("total", 0L), ("firstSeen", null))));
        var spread = AppInsightsTelemetry.ToBlastRadius(signature, Row(("total", 9L), ("aroundCount", 4L), ("aroundOperations", 3L), ("aroundUsers", 2L), ("firstSeen", null)))!;
        Assert.Equal(("POST /pay returning 502", 3L, (DateTimeOffset?)null), (spread.Signature, spread.AroundOperations, spread.FirstSeen));
    }

    [Fact]
    public void Slo_query_maps_every_name_to_its_service_with_its_threshold()
    {
        var kql = AppInsightsTelemetry.SloQuery([new SloRequest("orders", ["orders", "orders-api"], 500, 30)]);

        Assert.Contains("'orders', 'orders', 500, 30", kql);
        Assert.Contains("'orders-api', 'orders', 500, 30", kql);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(kql, "'orders', 'orders'"));
        Assert.Contains("sumif(itemCount, timestamp > ago(1h) and duration > slowMs)", kql);
    }

    [Fact]
    public void Slo_rows_become_windows()
    {
        var (service, windows) = AppInsightsTelemetry.ToSloWindows(Row(("service", "orders"), ("t1h", 1200L), ("f1h", 12.0), ("s1h", 3L), ("twin", 9000L)));

        Assert.Equal("orders", service);
        Assert.Equal(new SloCounts(1200, 12, 3), windows.Last1h);
        Assert.Equal(9000, windows.Window.Total);
    }

    [Fact]
    public void Searches_quote_the_text_and_use_exact_times()
    {
        var from = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.FromHours(1));
        var kql = AppInsightsTelemetry.FindOperationsQuery(new OperationSearch(" jo'b@contoso.com ", from, from.AddHours(1)));

        Assert.Contains(@"user_AuthenticatedId == 'jo\'b@contoso.com'", kql);
        Assert.Contains("let windowStart = datetime(2026-11-01T08:00:00.000Z);", kql);
    }

    [Fact]
    public void A_query_about_the_past_reaches_back_far_enough()
    {
        var now = new DateTimeOffset(2026, 11, 10, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromDays(10), AppInsightsTelemetry.RangeEndingAt(TimeSpan.FromDays(8), now.AddDays(-2), now));
        Assert.Equal(TimeSpan.FromDays(8), AppInsightsTelemetry.RangeEndingAt(TimeSpan.FromDays(8), null, now));
        Assert.Equal(TimeSpan.FromDays(8), AppInsightsTelemetry.RangeEndingAt(TimeSpan.FromDays(8), now.AddHours(1), now));
    }

    [Fact]
    public void Baselines_need_requests_or_dependencies()
    {
        Assert.Null(AppInsightsTelemetry.BaselinesQuery([new CallRecord { ItemType = "trace", Name = "x" }]));
        Assert.Contains("name in ('GET /x')", AppInsightsTelemetry.BaselinesQuery([new CallRecord { ItemType = "request", Name = "GET /x", Timestamp = DateTimeOffset.UnixEpoch }]));
    }
}
