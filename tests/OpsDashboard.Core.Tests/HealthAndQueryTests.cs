using OpsDashboard.Core.Health;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Queries;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class HealthAndQueryTests
{
    private static HealthEvent Event(HealthEventKind kind, bool active = true, DateTimeOffset? start = null, DateTimeOffset? end = null) =>
        new("azure", Guid.NewGuid().ToString(), kind, $"{kind} event", active, "test") { Start = start, End = end };

    private static HealthOverview Overview(params HealthEvent[] events) => new(events, [], [], [], T0);

    [Fact]
    public void Upcoming_maintenance_is_unfinished_planned_maintenance_soonest_first()
    {
        var later = Event(HealthEventKind.PlannedMaintenance, start: T0.AddDays(5));
        var sooner = Event(HealthEventKind.PlannedMaintenance, start: T0.AddDays(1));
        var finished = Event(HealthEventKind.PlannedMaintenance, start: T0.AddDays(-3), end: T0.AddDays(-2));
        var issue = Event(HealthEventKind.ServiceIssue);

        Assert.Equal([sooner, later], HealthRules.UpcomingMaintenance([later, finished, issue, sooner], T0));
    }

    [Fact]
    public void Active_service_issues_are_errors_and_resolved_ones_are_not_findings()
    {
        var findings = HealthRules.Findings(Overview(Event(HealthEventKind.ServiceIssue), Event(HealthEventKind.ServiceIssue, active: false)), T0);

        Assert.Equal(Severity.Error, Assert.Single(findings).Severity);
    }

    [Fact]
    public void Maintenance_is_a_finding_only_when_it_starts_within_three_days()
    {
        Assert.Single(HealthRules.Findings(Overview(Event(HealthEventKind.PlannedMaintenance, start: T0.AddDays(2))), T0));
        Assert.Empty(HealthRules.Findings(Overview(Event(HealthEventKind.PlannedMaintenance, start: T0.AddDays(10))), T0));
        Assert.StartsWith("Maintenance in progress",
            HealthRules.Findings(Overview(Event(HealthEventKind.PlannedMaintenance, start: T0.AddHours(-1), end: T0.AddHours(2))), T0).Single().Title);
    }

    [Fact]
    public void Unavailable_resources_are_errors_and_degraded_ones_warnings()
    {
        var health = new HealthOverview([], [new ResourceHealthStatus("azure", "/subs/x/vm1", "Unavailable", "t"), new ResourceHealthStatus("azure", "/subs/x/db1", "Degraded", "t")], [], [], T0);

        var findings = HealthRules.Findings(health, T0);

        Assert.Equal([Severity.Error, Severity.Warning], findings.Select(f => f.Severity));
        Assert.Equal("vm1 is unavailable", findings[0].Title);
    }

    private static QueryResult Rows(int count) =>
        new(["name"], Enumerable.Range(0, count).Select(i => (IReadOnlyList<string?>)[$"r{i}"]).ToList(), false, TimeSpan.Zero);

    [Fact]
    public void Pinned_queries_are_due_after_their_interval()
    {
        var query = new SavedQuery { Pinned = true, RefreshMinutes = 15 };
        var run = new QueryRun(query.Id, T0, Rows(1), null);

        Assert.True(QueryRules.IsDue(query, null, T0));
        Assert.False(QueryRules.IsDue(query, run, T0.AddMinutes(14)));
        Assert.True(QueryRules.IsDue(query, run, T0.AddMinutes(15)));
        Assert.False(QueryRules.IsDue(new SavedQuery { Pinned = false }, null, T0));
    }

    [Fact]
    public void Alert_fires_above_the_row_limit()
    {
        var query = new SavedQuery { AlertWhenRowsAbove = 2, AlertSeverity = Severity.Error };

        Assert.Null(QueryRules.Alert(query, Rows(2)));
        Assert.Equal(Severity.Error, QueryRules.Alert(query, Rows(3)));
        Assert.Null(QueryRules.Alert(new SavedQuery(), Rows(100)));
    }

    [Fact]
    public void A_single_number_result_is_compared_by_its_value()
    {
        var query = new SavedQuery { AlertWhenRowsAbove = 10 };
        var count = new QueryResult(["count_"], [["42"]], false, TimeSpan.Zero);

        Assert.Equal(Severity.Warning, QueryRules.Alert(query, count));
        Assert.Equal("value 42", QueryRules.Measure(count));
        Assert.Equal("3 row(s)", QueryRules.Measure(Rows(3)));
    }
}
