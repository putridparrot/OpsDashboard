using OpsDashboard.Core.Alerts;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Tests;

public sealed class AlertRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);
    private const string Rule = "/subscriptions/s1/resourceGroups/rg-mon/providers/microsoft.insights/scheduledqueryrules/gw-timeout";
    private const string Target = "/subscriptions/s1/resourceGroups/rg-prod/providers/microsoft.insights/components/orders-prod-insights";

    private static CloudAlert Alert(DateTimeOffset start, bool fired = true, string state = "New", Severity severity = Severity.Warning,
        string rule = Rule, string target = Target, string name = "Gateway timeouts") =>
        new("azure", $"/alerts/{Guid.NewGuid()}", name, severity, start, "Azure Monitor alerts")
        {
            Fired = fired,
            State = state,
            RuleId = rule,
            TargetId = target,
            SeverityLabel = "Sev3",
            EnvironmentName = "prod",
        };

    [Theory]
    [InlineData(true, "New", true)]
    [InlineData(true, "Acknowledged", true)]
    [InlineData(true, "Closed", false)]
    [InlineData(false, "New", false)]
    public void Still_firing_means_fired_and_not_closed(bool fired, string state, bool expected) =>
        Assert.Equal(expected, Alert(Now, fired, state).StillFiring);

    [Fact]
    public void Repeat_firings_of_a_rule_on_a_target_are_one_group()
    {
        var groups = AlertRules.Group(
        [
            Alert(Now.AddHours(-5), fired: false),
            Alert(Now.AddHours(-1)),
            Alert(Now.AddHours(-3), fired: false),
            Alert(Now.AddHours(-2), fired: false, target: "/subscriptions/s1/resourceGroups/rg-prod/providers/microsoft.insights/components/other"),
        ]);

        Assert.Equal(2, groups.Count);
        var first = groups[0];
        Assert.Equal(3, first.Count);
        Assert.True(first.StillFiring);
        Assert.Equal((Now.AddHours(-5), Now.AddHours(-1)), (first.First, first.Last));
        Assert.False(groups[1].StillFiring);
    }

    [Fact]
    public void Alerts_with_no_rule_id_are_grouped_by_name() =>
        Assert.Equal(2, AlertRules.Group([Alert(Now, rule: "", name: "Disk full"), Alert(Now.AddHours(-1), rule: "", name: "disk full"), Alert(Now, rule: "", name: "CPU high")]).Count);

    [Fact]
    public void Still_firing_and_worse_groups_come_first()
    {
        var groups = AlertRules.Group(
        [
            Alert(Now, fired: false, severity: Severity.Critical, target: "/a"),
            Alert(Now.AddHours(-2), severity: Severity.Warning, target: "/b"),
            Alert(Now.AddHours(-3), severity: Severity.Error, target: "/c"),
        ]);

        Assert.Equal(["/c", "/b", "/a"], groups.Select(g => g.Latest.TargetId));
        Assert.Equal(Severity.Error, groups[0].Severity);
    }

    [Fact]
    public void Describes_a_group()
    {
        var group = AlertRules.Group([Alert(Now.AddHours(-2), fired: false), Alert(Now)])[0];

        Assert.StartsWith("Fired 2 times between", AlertRules.Describe(group));
        Assert.EndsWith("still firing", AlertRules.Describe(group));
    }

    [Fact]
    public void A_finding_per_rule_and_target_still_firing_recently()
    {
        var groups = AlertRules.Group(
        [
            Alert(Now.AddHours(-1), severity: Severity.Error) with { Link = "https://portal/alert", ConditionSummary = "Query result 14, threshold > 0" },
            Alert(Now.AddHours(-2), severity: Severity.Error),
            Alert(Now.AddHours(-1), fired: false, target: "/resolved"),
            Alert(Now.AddDays(-10), target: "/stale"),
            Alert(Now.AddHours(-1), state: "Closed", target: "/closed"),
        ]);

        var finding = Assert.Single(AlertRules.Findings(groups, Now));

        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal("Alert: Gateway timeouts on orders-prod-insights (Sev3)", finding.Title);
        Assert.Contains("Query result 14", finding.Detail);
        Assert.StartsWith("alert/azure|", finding.Key);
        Assert.Equal(Target, finding.ResourceId);
        Assert.Contains(finding.Evidence, e => e.Url == "https://portal/alert");
        Assert.Contains(finding.Evidence, e => e.Url == "azure/alerts?q=Gateway%20timeouts");
    }

    [Fact]
    public void History_stays_within_what_can_be_read()
    {
        Assert.Equal(AlertRules.MaxHistory, AlertRules.Clamp(TimeSpan.FromDays(90)));
        Assert.Equal(TimeSpan.FromHours(1), AlertRules.Clamp(TimeSpan.Zero));
    }
}
