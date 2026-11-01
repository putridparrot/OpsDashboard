using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class FindingReconcilerTests
{
    private const string Check = "check";
    private static readonly DateTimeOffset T1 = T0.AddMinutes(5);

    private static FindingReport Report(string key = "a", Severity severity = Severity.Warning) => new(key, severity, $"title {key}", "detail");

    private static Finding Existing(string key = "a", FindingStatus status = FindingStatus.Open, int occurrences = 1) =>
        FindingReconciler.Reconcile(Check, [], [Report(key)], T0).Single() with { Status = status, Occurrences = occurrences };

    [Fact]
    public void New_report_becomes_an_open_finding()
    {
        var finding = FindingReconciler.Reconcile(Check, [], [Report()], T0).Single();

        Assert.Equal("check/a", finding.Key);
        Assert.Equal(FindingStatus.Open, finding.Status);
        Assert.Equal(T0, finding.FirstSeen);
        Assert.Equal(T0, finding.LastSeen);
        Assert.Equal(1, finding.Occurrences);
        Assert.False(finding.Reopened);
    }

    [Fact]
    public void Repeat_report_updates_last_seen_count_and_details_but_keeps_first_seen()
    {
        var finding = FindingReconciler.Reconcile(Check, [Existing()], [Report(severity: Severity.Error)], T1).Single();

        Assert.Equal(T0, finding.FirstSeen);
        Assert.Equal(T1, finding.LastSeen);
        Assert.Equal(2, finding.Occurrences);
        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal(FindingStatus.Open, finding.Status);
    }

    [Fact]
    public void Muted_finding_stays_muted_while_reported()
    {
        var finding = FindingReconciler.Reconcile(Check, [Existing(status: FindingStatus.Muted)], [Report()], T1).Single();

        Assert.Equal(FindingStatus.Muted, finding.Status);
    }

    [Theory]
    [InlineData(FindingStatus.Resolved)]
    [InlineData(FindingStatus.Cleared)]
    public void Resolved_or_cleared_finding_that_comes_back_reopens(FindingStatus status)
    {
        var finding = FindingReconciler.Reconcile(Check, [Existing(status: status)], [Report()], T1).Single();

        Assert.Equal(FindingStatus.Open, finding.Status);
        Assert.True(finding.Reopened);
        Assert.Equal(T1, finding.StatusChangedAt);
    }

    [Theory]
    [InlineData(FindingStatus.Open)]
    [InlineData(FindingStatus.Muted)]
    public void Finding_no_longer_reported_is_cleared(FindingStatus status)
    {
        var finding = FindingReconciler.Reconcile(Check, [Existing(status: status)], [], T1).Single();

        Assert.Equal(FindingStatus.Cleared, finding.Status);
        Assert.Equal(T1, finding.StatusChangedAt);
    }

    [Fact]
    public void Resolved_finding_not_reported_is_unchanged()
    {
        Assert.Empty(FindingReconciler.Reconcile(Check, [Existing(status: FindingStatus.Resolved)], [], T1));
    }

    [Fact]
    public void Duplicate_reports_in_one_run_count_once()
    {
        var changed = FindingReconciler.Reconcile(Check, [], [Report(), Report()], T0);

        Assert.Single(changed);
    }

    [Fact]
    public void Keys_are_namespaced_by_check_so_checks_do_not_collide()
    {
        var other = FindingReconciler.Reconcile("other", [], [Report()], T0).Single();

        Assert.NotEqual(Existing().Key, other.Key);
    }
}
