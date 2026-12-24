using OpsDashboard.Core.Managed;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Tests;

public class RealtimeRulesTests
{
    /// <summary>Nothing wrong with it; each test changes one thing.</summary>
    private static readonly RealtimeService Healthy = new("azure", "/signalr/chat", "chat", "Azure SignalR Service")
    {
        Tier = "Standard", Units = 2, ConnectionQuota = 2000, ServiceMode = "Default", LocalAuthDisabled = true,
    };

    private static ResourceMetrics Metrics(params (string Name, double? Now, double? Before)[] values) =>
        new(values.ToDictionary(v => v.Name, v => new MetricWindow(v.Now, v.Before)));

    private static ResourceMetrics Closes(params (string Reason, double Count)[] closes) =>
        ResourceMetrics.None with { Breakdown = closes.ToDictionary(c => c.Reason, c => c.Count) };

    private static void AssertOnly(string key, Severity severity, IReadOnlyList<ManagedProblem> problems)
    {
        var problem = Assert.Single(problems);
        Assert.Equal((key, severity, $"realtime.{key}"), (problem.Key, problem.Severity, problem.Why.RuleId));
        Assert.StartsWith("chat", problem.Title);
        Assert.NotEmpty(problem.Why.WhatToCheck);
    }

    [Fact]
    public void A_healthy_service_has_no_problems()
    {
        Assert.Empty(RealtimeRules.Judge(Healthy, ResourceMetrics.None));
        Assert.Empty(RealtimeRules.Judge(Healthy, Metrics(
            (RealtimeMetrics.Connections, 100, 100), (RealtimeMetrics.QuotaPercent, 5, 5), (RealtimeMetrics.ServerLoad, 10, 10), (RealtimeMetrics.ServerConnections, 5, 5))));
    }

    [Theory]
    [InlineData(80, Severity.Warning)]
    [InlineData(90, Severity.Error)]
    public void Near_the_connection_quota(double percent, Severity severity)
    {
        AssertOnly("quota", severity, RealtimeRules.Judge(Healthy, Metrics((RealtimeMetrics.QuotaPercent, percent, null))));
        Assert.Empty(RealtimeRules.Judge(Healthy, Metrics((RealtimeMetrics.QuotaPercent, 79.9, null))));
    }

    [Fact]
    public void The_quota_is_worked_out_from_connections_when_it_is_not_reported()
    {
        AssertOnly("quota", Severity.Warning, RealtimeRules.Judge(Healthy, Metrics((RealtimeMetrics.Connections, 1600, null))));
        Assert.Empty(RealtimeRules.Judge(Healthy with { ConnectionQuota = null }, Metrics((RealtimeMetrics.Connections, 1600, null))));
        Assert.Empty(RealtimeRules.Judge(Healthy, Metrics((RealtimeMetrics.Connections, 1600, null), (RealtimeMetrics.QuotaPercent, 10, null)))); // the service's own figure wins
    }

    [Theory]
    [InlineData(80, Severity.Warning)]
    [InlineData(90, Severity.Error)]
    public void Server_load(double load, Severity severity)
    {
        AssertOnly("server-load", severity, RealtimeRules.Judge(Healthy, Metrics((RealtimeMetrics.ServerLoad, load, null))));
        Assert.Empty(RealtimeRules.Judge(Healthy, Metrics((RealtimeMetrics.ServerLoad, 79.9, null))));
    }

    [Theory]
    [InlineData(990, 10, true)]
    [InlineData(0, 9, false)] // too few to matter
    [InlineData(2000, 10, false)] // under 1% of them
    public void Abnormal_closes_need_ten_and_one_percent(double normal, double dropped, bool problem)
    {
        var problems = RealtimeRules.Judge(Healthy, Closes(("Normal", normal), ("PingTimeout", dropped)));

        if (problem)
            AssertOnly("abnormal-closes", Severity.Warning, problems);
        else
            Assert.Empty(problems);
    }

    [Fact]
    public void Normal_closes_are_never_a_problem() => Assert.Empty(RealtimeRules.Judge(Healthy, Closes(("normal", 5000))));

    [Fact]
    public void Abnormal_closes_name_the_three_commonest_reasons_and_what_they_mean()
    {
        var cause = Assert.Single(RealtimeRules.Judge(Healthy, Closes(("Throttled", 5), ("NoAvailableServer", 40), ("SomethingNew", 30), ("PingTimeout", 20)))).Why.LikelyCause;

        Assert.Contains("40 NoAvailableServer (no app server was connected", cause);
        Assert.Contains("30 SomethingNew (other)", cause);
        Assert.Contains("20 PingTimeout", cause);
        Assert.DoesNotContain("Throttled", cause);
    }

    [Fact]
    public void App_servers_that_went_away_are_an_error()
    {
        var gone = Metrics((RealtimeMetrics.ServerConnections, 0, 5));

        AssertOnly("no-app-servers", Severity.Error, RealtimeRules.Judge(Healthy, gone));
        Assert.Empty(RealtimeRules.Judge(Healthy with { ServiceMode = "Serverless" }, gone)); // has no app servers
        Assert.Empty(RealtimeRules.Judge(Healthy, Metrics((RealtimeMetrics.ServerConnections, 0, 0)))); // never had any: not in use
        Assert.Empty(RealtimeRules.Judge(Healthy, Metrics((RealtimeMetrics.ServerConnections, null, 5)))); // not known
    }

    [Fact]
    public void Settings_worth_knowing_about()
    {
        AssertOnly("free-tier", Severity.Info, RealtimeRules.Judge(Healthy with { Tier = "Free" }, ResourceMetrics.None));
        AssertOnly("local-auth", Severity.Info, RealtimeRules.Judge(Healthy with { LocalAuthDisabled = false }, ResourceMetrics.None));
        Assert.Empty(RealtimeRules.Judge(Healthy with { LocalAuthDisabled = null }, ResourceMetrics.None));
    }
}
