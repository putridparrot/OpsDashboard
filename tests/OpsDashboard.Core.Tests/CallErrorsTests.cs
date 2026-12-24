using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Core.Tests;

public class CallErrorsTests
{
    private static readonly IReadOnlyList<IErrorKnowledge> Knowledge = [new TelemetryErrorKnowledge()];

    private static ErrorDiagnosis Diagnose(CallRecord call, CallRecord? related = null) =>
        ErrorInsights.Diagnose(CallErrors.Text(call, related), Knowledge);

    [Theory]
    [InlineData("SQL", "207", "SQL 207")]
    [InlineData("SQL", "0", "SQL result 0")]
    [InlineData("SQL", "42109", "SQL 42109")]
    [InlineData("Http", "0", "No response")]
    [InlineData("HTTP", "499", "HTTP 499")]
    [InlineData("Azure blob", "422", "HTTP 422")]
    [InlineData("Azure Service Bus", "Canceled", "Cancelled")]
    public void Dependency_result_codes_are_explained(string type, string resultCode, string code)
    {
        var call = new CallRecord { ItemType = "dependency", DependencyType = type, Name = "call", Target = "somewhere", ResultCode = resultCode, Failed = true };

        Assert.Contains(Diagnose(call).Known, k => k.Code == code);
    }

    [Fact]
    public void Codes_the_shared_rules_explain_are_not_explained_twice()
    {
        var call = new CallRecord { ItemType = "dependency", DependencyType = "SQL", Name = "db", ResultCode = "40613", Failed = true };

        Assert.Single(Diagnose(call).Known, k => k.Code == "SQL 40613");
        Assert.Empty(new TelemetryErrorKnowledge().Known(CallErrors.Text(call)));
    }

    [Fact]
    public void An_http_status_on_a_dependency_reaches_the_shared_http_rules()
    {
        var call = new CallRecord { ItemType = "dependency", DependencyType = "Http", Name = "GET /api/charges", Target = "payments.shop.svc.cluster.local", ResultCode = "503", Failed = true };

        var text = CallErrors.Text(call);
        var d = Diagnose(call);

        Assert.Contains("status code 503", text);
        Assert.Contains(d.Known, k => k.Code == "HTTP 503");
        Assert.Equal("Kubernetes Service", Assert.Single(d.Dependencies).Service);
    }

    [Fact]
    public void An_exception_is_read_with_its_inner_exception_and_method()
    {
        var call = new CallRecord
        {
            ItemType = "exception", Name = "System.InvalidOperationException", OuterMessage = "Could not save the charge.",
            InnermostType = "Microsoft.Data.SqlClient.SqlException", InnermostMessage = "Login failed for user '<token-identified principal>'.",
            Method = "Payments.Data.ChargeRepository.SaveAsync", Failed = true,
        };

        var d = Diagnose(call);

        Assert.Equal(("System.InvalidOperationException", "ChargeRepository.SaveAsync"), (d.ExceptionType, d.Location));
        Assert.Contains(d.Known, k => k.Code == "SQL 18456");
        Assert.Equal(FailureKind.Auth, d.Kind);
    }

    [Fact]
    public void A_failed_call_picks_up_the_exception_logged_after_it()
    {
        var at = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        var dep = new CallRecord { ItemType = "dependency", DependencyType = "SQL", Target = "x.database.windows.net", Role = "payments", Id = "d1", ParentId = "r1", Failed = true, Timestamp = at };
        var other = new CallRecord { ItemType = "exception", Name = "System.TimeoutException", Role = "orders", Timestamp = at.AddSeconds(1) };
        var mine = new CallRecord { ItemType = "exception", Name = "Microsoft.Data.SqlClient.SqlException", OuterMessage = "Execution Timeout Expired.", Role = "payments", ParentId = "r1", Timestamp = at.AddSeconds(2) };

        var related = CallErrors.RelatedException([dep, other, mine], dep);

        Assert.Same(mine, related);
        Assert.Equal("Microsoft.Data.SqlClient.SqlException", Diagnose(dep, related).ExceptionType);
    }
}

public class TelemetryFindingsTests
{
    [Fact]
    public void A_slowdown_finding_links_to_the_page_and_says_where_to_look()
    {
        var group = new PerfGroup { Kind = PerfKind.Dependency, Role = "orders", Type = "SQL", Target = "db.net", Recent = new(500, 100, 2000, 0), Baseline = new(1000, 100, 400, 0) };
        var slowdown = PerformanceRules.Evaluate(group)!;

        var finding = TelemetryFindings.Slowdown("prod", slowdown);

        Assert.Equal("perf|prod|orders|dependency|db.net", finding.Key);
        Assert.Equal(Model.Severity.Error, finding.Severity);
        Assert.Contains("DTU", Assert.Single(finding.Explanation!.WhatToCheck));
        Assert.StartsWith("/performance?env=prod", Assert.Single(finding.Evidence).Url);
    }

    [Fact]
    public void A_service_target_keeps_one_key_as_it_escalates_and_nothing_is_raised_on_track()
    {
        SloStatus Status(SloState state) => new("orders", "prod", SloKind.Availability, 99.5, state) { AchievedPercent = 99, Burn1h = 20, Burn6h = 8 };

        var slow = TelemetryFindings.Slo(Status(SloState.SlowBurn), 30)!;
        var fast = TelemetryFindings.Slo(Status(SloState.FastBurn), 30)!;

        Assert.Equal(slow.Key, fast.Key);
        Assert.Equal((Model.Severity.Warning, Model.Severity.Error), (slow.Severity, fast.Severity));
        Assert.Null(TelemetryFindings.Slo(Status(SloState.Ok), 30));
        Assert.Null(TelemetryFindings.Slo(Status(SloState.NoData), 30));
    }

    [Fact]
    public void New_and_regressed_issues_are_raised_and_a_handful_is_not()
    {
        var now = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        var issue = new IssueSummary
        {
            ProblemId = "NullRef at A", Last24h = 4, Users = 12, Services = ["orders"], FirstSeen = now.AddHours(-3), LastSeen = now, SampleOperationId = "op1",
        };

        Assert.Null(IssueRules.Finding("prod", issue, IssueStatus.New));
        var many = IssueRules.Finding("prod", issue with { Last24h = 5 }, IssueStatus.New)!;
        Assert.Equal(("issue|prod|NullRef at A|new", Model.Severity.Error), (many.Key, many.Severity));
        Assert.Equal(["/issues?env=prod&problem=NullRef%20at%20A", "/investigate?env=prod&op=op1"], many.Evidence.Select(e => e.Url));
        Assert.Equal(Model.Severity.Error, IssueRules.Finding("prod", issue, IssueStatus.Regressed)!.Severity);
        Assert.Null(IssueRules.Finding("prod", issue with { Last24h = 500 }, IssueStatus.Open));
    }
}
