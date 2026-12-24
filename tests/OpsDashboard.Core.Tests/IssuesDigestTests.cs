using OpsDashboard.Core.Model;
using OpsDashboard.Core.Telemetry;
using OpsDashboard.Plugins.Telemetry;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class IssuesDigestTests
{
    private static IssueSummary Issue(string id, DateTimeOffset firstSeen, long last24h = 3, long previous24h = 3, long users = 1) => new()
    {
        ProblemId = id, Type = "System.TimeoutException", Method = "Orders.Get", FirstSeen = firstSeen, LastSeen = T0,
        Last24h = last24h, Previous24h = previous24h, Users = users,
    };

    [Fact]
    public void New_regressed_and_trending_issues_are_listed_worst_first()
    {
        var since = T0.AddDays(-1);
        var section = IssuesDigest.Section(
        [
            ("prod", Issue("new", T0.AddHours(-3)), IssueStatus.New),
            ("prod", Issue("back", T0.AddDays(-9)), IssueStatus.Regressed),
            ("prod", Issue("climbing", T0.AddDays(-9), last24h: 40, previous24h: 10), IssueStatus.Open),
            ("prod", Issue("quiet", T0.AddDays(-9)), IssueStatus.Open),
            ("prod", Issue("ignored", T0.AddHours(-3)), IssueStatus.Ignored),
        ], since);

        Assert.Equal("1 new, 1 came back, 1 trending up", section.Summary);
        Assert.True(section.NeedsAttention);
        Assert.Equal(["came back", "new", "trending up"], section.Items.Select(i => i.Detail!.Split(':')[0]));
        Assert.Equal("TimeoutException in Orders.Get", section.Items[0].Title);
    }

    [Fact]
    public void A_new_issue_hitting_many_users_needs_attention()
    {
        var section = IssuesDigest.Section([("prod", Issue("new", T0.AddHours(-3), users: 50), IssueStatus.New)], T0.AddDays(-1));

        Assert.True(section.NeedsAttention);
        Assert.Equal(Severity.Error, section.Items.Single().Severity);
    }
}
