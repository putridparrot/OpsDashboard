using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Planning;
using OpsDashboard.Core.Storage;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class PlannedWorkTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    private static PlannedWork Work(string title = "Release", DateTimeOffset? start = null, int minutes = 60, bool letCritical = true, params string[] environments) => new()
    {
        Title = title,
        Start = start ?? T0.AddMinutes(-10),
        End = (start ?? T0.AddMinutes(-10)).AddMinutes(minutes),
        LetCriticalThrough = letCritical,
        Environments = environments,
    };

    [Fact]
    public void Active_work_covering_the_environment_holds_a_finding()
    {
        var work = Work(environments: "prod");

        Assert.Same(work, PlannedWorkRules.Holding([work], "prod", Severity.Error, T0));
        Assert.Same(work, PlannedWorkRules.Holding([work], "PROD", Severity.Error, T0));
    }

    [Fact]
    public void Work_doesnt_hold_other_environments_or_after_it_ends_or_before_it_starts()
    {
        var work = Work(environments: "prod");

        Assert.Null(PlannedWorkRules.Holding([work], "test", Severity.Error, T0));
        Assert.Null(PlannedWorkRules.Holding([work], "prod", Severity.Error, work.End));
        Assert.Null(PlannedWorkRules.Holding([work], "prod", Severity.Error, work.Start.AddSeconds(-1)));
    }

    [Fact]
    public void Critical_findings_get_through_unless_the_work_says_otherwise()
    {
        Assert.Null(PlannedWorkRules.Holding([Work()], "prod", Severity.Critical, T0));
        Assert.NotNull(PlannedWorkRules.Holding([Work(letCritical: false)], "prod", Severity.Critical, T0));
    }

    [Fact]
    public void A_finding_with_no_environment_is_only_held_by_work_covering_all_environments()
    {
        Assert.Null(PlannedWorkRules.Holding([Work(environments: "prod")], null, Severity.Warning, T0));
        Assert.NotNull(PlannedWorkRules.Holding([Work()], null, Severity.Warning, T0));
    }

    [Fact]
    public void The_work_ending_last_holds()
    {
        var shorter = Work("short", minutes: 30);
        var longer = Work("long", minutes: 120);

        Assert.Same(longer, PlannedWorkRules.Holding([shorter, longer], "prod", Severity.Warning, T0));
    }

    [Theory]
    [InlineData("", 60, "title")]
    [InlineData("Release", 0, "end after")]
    [InlineData("Release", 60 * 24 * 8, "7 days")]
    public void Invalid_work_is_refused(string title, int minutes, string expected)
    {
        var errors = PlannedWorkRules.Validate(Work(title, minutes: minutes));

        Assert.Contains(errors, e => e.Contains(expected, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Service_saves_ends_and_deletes_work()
    {
        var time = new ManualTime(T0);
        var service = new PlannedWorkService(new DocumentStore(_db), time);
        var work = Work();

        Assert.Empty(service.Save(work));
        Assert.Single(service.Active());

        service.End(work.Id);
        Assert.Empty(service.Active());
        Assert.Equal(T0, service.All().Single().End);

        service.Delete(work.Id);
        Assert.Empty(service.All());
    }

    [Fact]
    public void Work_ended_more_than_30_days_ago_is_forgotten_when_saving()
    {
        var time = new ManualTime(T0);
        var service = new PlannedWorkService(new DocumentStore(_db), time);
        service.Save(Work("old", start: T0.AddDays(-40)));

        service.Save(Work("new"));

        Assert.Equal("new", service.All().Single().Title);
    }
}

public sealed class ReconcileOptionsTests
{
    private const string Check = "check";

    private static FindingReport Report(string key = "a", Severity severity = Severity.Warning, string? env = "prod") =>
        new(key, severity, $"title {key}", "detail") { EnvironmentName = env };

    private static Finding Open(string key = "a", string? env = "prod", DateTimeOffset? lastSeen = null) =>
        FindingReconciler.Reconcile(Check, [], [Report(key, env: env)], lastSeen ?? T0).Single();

    private static PlannedWork Work(bool letCritical = true) => new() { Title = "Release 4.2", Start = T0.AddMinutes(-5), End = T0.AddMinutes(55), LetCriticalThrough = letCritical };

    [Fact]
    public void A_new_finding_during_planned_work_is_held_until_it_ends_and_settles()
    {
        var finding = FindingReconciler.Reconcile(Check, [], [Report()], T0, new ReconcileOptions { PlannedWork = [Work()] }).Single();

        Assert.Equal(T0.AddMinutes(55) + PlannedWorkRules.SettleTime, finding.HeldUntil);
        Assert.Equal("Release 4.2", finding.HeldFor);
        Assert.True(finding.IsHeld(T0));
        Assert.False(finding.IsHeld(finding.HeldUntil!.Value));
    }

    [Fact]
    public void A_critical_finding_isnt_held()
    {
        var finding = FindingReconciler.Reconcile(Check, [], [Report(severity: Severity.Critical)], T0, new ReconcileOptions { PlannedWork = [Work()] }).Single();

        Assert.Null(finding.HeldUntil);
    }

    [Fact]
    public void A_finding_already_alerting_isnt_held_after_the_fact()
    {
        var existing = Open(lastSeen: T0.AddMinutes(-30));

        var finding = FindingReconciler.Reconcile(Check, [existing], [Report()], T0, new ReconcileOptions { PlannedWork = [Work()] }).Single();

        Assert.Null(finding.HeldUntil);
    }

    [Fact]
    public void A_finding_coming_back_during_planned_work_is_held()
    {
        var cleared = Open(lastSeen: T0.AddHours(-3)) with { Status = FindingStatus.Cleared };

        var finding = FindingReconciler.Reconcile(Check, [cleared], [Report()], T0, new ReconcileOptions { PlannedWork = [Work()] }).Single();

        Assert.Equal(FindingStatus.Open, finding.Status);
        Assert.NotNull(finding.HeldUntil);
    }

    [Fact]
    public void A_held_finding_that_turns_critical_is_released()
    {
        var held = FindingReconciler.Reconcile(Check, [], [Report()], T0, new ReconcileOptions { PlannedWork = [Work()] }).Single();

        var finding = FindingReconciler.Reconcile(Check, [held], [Report(severity: Severity.Critical)], T0.AddMinutes(5), new ReconcileOptions { PlannedWork = [Work()] }).Single();

        Assert.Null(finding.HeldUntil);
    }

    [Fact]
    public void A_finding_isnt_cleared_until_it_has_been_missing_for_the_grace_period()
    {
        var existing = Open(lastSeen: T0);
        var options = new ReconcileOptions { ClearAfter = TimeSpan.FromMinutes(30) };

        Assert.Empty(FindingReconciler.Reconcile(Check, [existing], [], T0.AddMinutes(15), options));
        Assert.Equal(FindingStatus.Cleared, FindingReconciler.Reconcile(Check, [existing], [], T0.AddMinutes(30), options).Single().Status);
    }

    [Fact]
    public void Nothing_is_cleared_when_auto_clear_is_off()
    {
        var existing = Open(lastSeen: T0.AddDays(-1));

        Assert.Empty(FindingReconciler.Reconcile(Check, [existing], [], T0, new ReconcileOptions { AutoClear = false }));
    }

    [Fact]
    public void A_blind_spot_naming_an_environment_protects_only_that_environments_findings()
    {
        var prod = Open("p", "prod", T0.AddHours(-1));
        var test = Open("t", "test", T0.AddHours(-1));
        var options = new ReconcileOptions
        {
            BlindSpots = [new BlindSpot("Telemetry", "prod's issues", "No access.")],
            EnvironmentNames = ["prod", "test"],
        };

        var changed = FindingReconciler.Reconcile(Check, [prod, test], [], T0, options);

        Assert.Equal("check/t", Assert.Single(changed).Key);
    }

    [Fact]
    public void A_blind_spot_naming_no_environment_protects_every_finding()
    {
        var prod = Open("p", "prod", T0.AddHours(-1));
        var options = new ReconcileOptions
        {
            BlindSpots = [new BlindSpot("Azure Resource Graph", "subscription 123", "Not visible to your sign-in.")],
            EnvironmentNames = ["prod", "test"],
        };

        Assert.Empty(FindingReconciler.Reconcile(Check, [prod], [], T0, options));
    }

    [Fact]
    public void An_environment_name_inside_another_word_doesnt_count()
    {
        var prod = Open("p", "prod", T0.AddHours(-1));
        var options = new ReconcileOptions
        {
            BlindSpots = [new BlindSpot("Telemetry", "preprod's issues", "No access.")],
            EnvironmentNames = ["prod", "preprod"],
        };

        Assert.Single(FindingReconciler.Reconcile(Check, [prod], [], T0, options));
    }

    [Fact]
    public void Finding_service_leaves_held_findings_out_of_alerting()
    {
        using var db = LocalDatabase.InMemory();
        var time = new ManualTime(T0);
        var planned = new PlannedWorkService(new DocumentStore(db), time);
        planned.Save(Work());
        var findings = new FindingService(new FindingStore(db), time, plannedWork: planned);

        findings.ApplyCheckResult(Check, [Report("held"), Report("loud", Severity.Critical)]);

        Assert.Equal(2, findings.Open().Count);
        Assert.Equal("check/loud", Assert.Single(findings.Alerting()).Key);

        time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(2, findings.Alerting().Count);
    }

    [Fact]
    public void Releasing_a_held_finding_makes_it_alert()
    {
        using var db = LocalDatabase.InMemory();
        var time = new ManualTime(T0);
        var planned = new PlannedWorkService(new DocumentStore(db), time);
        planned.Save(Work());
        var findings = new FindingService(new FindingStore(db), time, plannedWork: planned);
        findings.ApplyCheckResult(Check, [Report()]);

        findings.Release("check/a");

        Assert.Single(findings.Alerting());
    }
}
