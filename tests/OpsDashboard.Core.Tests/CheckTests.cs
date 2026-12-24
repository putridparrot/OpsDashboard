using Microsoft.Extensions.Logging.Abstractions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class CheckTests : IDisposable
{
    private static readonly ExplanationEngine Engine = new(CommonRules.All);
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    private static MonitorContext Context(params EnvironmentDefinition[] envs) => new(envs, T0);

    [Fact]
    public async Task Sign_in_check_raises_a_finding_when_not_signed_in()
    {
        var check = new SignInCheck([new FakeSignIn("fake", () => new SignInStatus(false, "cli") { Problem = Why() })], Engine);

        var result = await check.RunAsync(Context(Env("prod", Scope("s1"))), CancellationToken.None);

        var finding = Assert.Single(result.Findings);
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal(Why().RuleId, finding.Explanation!.RuleId);
    }

    [Fact]
    public async Task Sign_in_check_is_quiet_when_signed_in()
    {
        var check = new SignInCheck([new FakeSignIn("fake", () => new SignInStatus(true, "cli", "me"))], Engine);

        var result = await check.RunAsync(Context(Env("prod", Scope("s1"))), CancellationToken.None);

        Assert.Empty(result.Findings);
        Assert.Empty(result.BlindSpots);
    }

    [Fact]
    public async Task Sign_in_check_lists_providers_with_no_plugin_as_blind_spots()
    {
        var check = new SignInCheck([], Engine);

        var result = await check.RunAsync(Context(Env("prod", Scope("s1", provider: "aws"))), CancellationToken.None);

        Assert.Contains("aws", Assert.Single(result.BlindSpots).What);
    }

    [Fact]
    public async Task Scope_check_raises_a_finding_for_scopes_that_are_not_visible()
    {
        var discovery = new FakeDiscovery("fake", parent => parent is null ? [Scope("s1")] : []);
        var check = new ScopeAccessCheck([discovery], Engine);

        var result = await check.RunAsync(Context(Env("prod", Scope("s1"), Scope("gone"))), CancellationToken.None);

        var finding = Assert.Single(result.Findings);
        Assert.Equal("gone", finding.ResourceId);
        Assert.Equal("show gone", finding.Explanation!.Command);
    }

    [Fact]
    public async Task Scope_check_looks_for_child_scopes_under_their_parent()
    {
        var group = Scope("s1/rg", kind: ScopeKinds.ResourceGroup);
        var discovery = new FakeDiscovery("fake", parent => parent is null ? [Scope("s1")] : [group]);
        var check = new ScopeAccessCheck([discovery], Engine);

        var result = await check.RunAsync(Context(Env("prod", group)), CancellationToken.None);

        Assert.Empty(result.Findings);
    }

    [Fact]
    public async Task Scope_check_reports_a_blind_spot_not_a_finding_when_listing_fails()
    {
        var discovery = new FakeDiscovery("fake", _ => throw new SdkStyleException(403, "Forbidden", "no"));
        var check = new ScopeAccessCheck([discovery], Engine);

        var result = await check.RunAsync(Context(Env("prod", Scope("s1"))), CancellationToken.None);

        Assert.Empty(result.Findings);
        Assert.Equal("core.forbidden", Assert.Single(result.BlindSpots).Explanation!.RuleId);
    }

    [Fact]
    public async Task Scheduler_turns_reports_into_findings_and_a_failed_run_keeps_them()
    {
        var time = new ManualTime(T0);
        var findings = new FindingService(new FindingStore(_db), time);
        var settings = new SettingsService(new SettingsStore(_db));
        var task = new ScriptedTask();
        var scheduler = new MonitorScheduler([task], findings, new CheckRunStore(_db), new BlindSpotHistory(new DocumentStore(_db)), settings, Engine, time, NullLogger<MonitorScheduler>.Instance);

        task.Next = () => new MonitorResult([new FindingReport("k", Severity.Warning, "t", "d")], []);
        var ok = await scheduler.RunAsync(task, CancellationToken.None);
        Assert.True(ok.Succeeded);
        Assert.Single(findings.Open());

        task.Next = () => throw new SdkStyleException(429, "TooManyRequests", "slow");
        var failed = await scheduler.RunAsync(task, CancellationToken.None);
        Assert.False(failed.Succeeded);
        Assert.Equal("core.throttled", failed.Explanation!.RuleId);
        Assert.Single(findings.Open());

        task.Next = () => MonitorResult.Empty;
        await scheduler.RunAsync(task, CancellationToken.None);
        Assert.Single(findings.Open()); // not reported once: still within the grace period

        time.Advance(TimeSpan.FromMinutes(30));
        await scheduler.RunAsync(task, CancellationToken.None);
        Assert.Empty(findings.Open());
        Assert.Equal(FindingStatus.Cleared, findings.All().Single().Status);
    }

    private sealed class ScriptedTask : IMonitorTask
    {
        public Func<MonitorResult> Next { get; set; } = () => MonitorResult.Empty;
        public string Id => "scripted";
        public string Name => "Scripted";
        public string Description => "";
        public TimeSpan Interval => TimeSpan.FromMinutes(1);
        public Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken) => Task.FromResult(Next());
    }
}
