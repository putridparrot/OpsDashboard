using OpsDashboard.Core.Managed;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Tests;

public class CacheRulesTests
{
    /// <summary>Nothing wrong with it; each test changes one thing.</summary>
    private static readonly CacheInstance Healthy = new("azure", "/caches/cart", "cart", "Azure Cache for Redis")
    {
        Port = 6379, TlsPort = 6380, NonTlsPortEnabled = false, MinimumTls = "1.2", Version = "6.0", Replicas = 1,
        PublicNetworkAccess = "Disabled", EvictionPolicy = "volatile-lru", MaxClients = 1000,
    };

    private static ResourceMetrics Metrics(params (string Name, double? Now, double? Before)[] values) =>
        new(values.ToDictionary(v => v.Name, v => new MetricWindow(v.Now, v.Before)));

    private static IReadOnlyList<ManagedProblem> Judge(CacheInstance cache) => CacheRules.Judge(cache, ResourceMetrics.None);

    private static IReadOnlyList<ManagedProblem> Judge(params (string Name, double? Now, double? Before)[] values) => CacheRules.Judge(Healthy, Metrics(values));

    private static void AssertOnly(string key, Severity severity, IReadOnlyList<ManagedProblem> problems)
    {
        var problem = Assert.Single(problems);
        Assert.Equal((key, severity, $"cache.{key}"), (problem.Key, problem.Severity, problem.Why.RuleId));
        Assert.StartsWith("cart ", problem.Title);
        Assert.NotEmpty(problem.Why.WhatToCheck);
    }

    [Fact]
    public void A_healthy_cache_has_no_problems()
    {
        Assert.Empty(Judge(Healthy)); // nor does one whose metrics can't be read
        Assert.Empty(Judge(
            (CacheMetrics.UsedMemoryPercent, 40, 40), (CacheMetrics.ServerLoad, 10, 10), (CacheMetrics.ConnectedClients, 50, 50), (CacheMetrics.Evictions, 0, 0),
            (CacheMetrics.Hits, 9_000, 9_000), (CacheMetrics.Misses, 500, 500), (CacheMetrics.LatencyMs, 1, 1), (CacheMetrics.Errors, 0, 0)));
    }

    [Fact]
    public void Settings_nobody_reported_are_not_problems() => Assert.Empty(Judge(new CacheInstance("azure", "/caches/cart", "cart", "test")));

    [Theory]
    [InlineData(79.9, null, null)]
    [InlineData(80, "memory-high", Severity.Warning)]
    [InlineData(89.9, "memory-high", Severity.Warning)]
    [InlineData(90, "memory-full", Severity.Error)]
    public void Memory(double percent, string? key, Severity? severity)
    {
        var problems = Judge((CacheMetrics.UsedMemoryPercent, percent, null));

        if (key is null)
            Assert.Empty(problems);
        else
            AssertOnly(key, severity!.Value, problems);
    }

    [Fact]
    public void A_full_cache_says_what_its_policy_will_do()
    {
        var full = Metrics((CacheMetrics.UsedMemoryPercent, 95, null));

        Assert.Contains("evicted", CacheRules.Judge(Healthy, full).Single().Why.LikelyCause);
        Assert.Contains("writes will start failing", CacheRules.Judge(Healthy with { EvictionPolicy = "noeviction" }, full).Single().Why.LikelyCause);
    }

    [Theory]
    [InlineData(5, null, true)]
    [InlineData(5, 0, true)]
    [InlineData(200, 100, true)]
    [InlineData(199, 100, false)] // it always evicts about this many
    [InlineData(0, 0, false)]
    [InlineData(0, 100, false)]
    public void Evictions_count_when_they_start_or_double(double now, int? before, bool problem)
    {
        var problems = Judge((CacheMetrics.Evictions, now, before));

        if (problem)
            AssertOnly("evicting", Severity.Warning, problems);
        else
            Assert.Empty(problems);
    }

    [Theory]
    [InlineData(80, Severity.Warning)]
    [InlineData(90, Severity.Error)]
    public void Server_load(double load, Severity severity)
    {
        AssertOnly("server-load", severity, Judge((CacheMetrics.ServerLoad, load, null)));
        Assert.Empty(Judge((CacheMetrics.ServerLoad, 79.9, null)));
    }

    [Fact]
    public void Connections_near_the_tiers_limit()
    {
        AssertOnly("connections", Severity.Warning, Judge((CacheMetrics.ConnectedClients, 850, null)));
        Assert.Empty(Judge((CacheMetrics.ConnectedClients, 849, null)));
        Assert.Empty(CacheRules.Judge(Healthy with { MaxClients = null }, Metrics((CacheMetrics.ConnectedClients, 50_000, null)))); // limit not known
    }

    [Theory]
    [InlineData(700, 300, 900, 100, true)]
    [InlineData(800, 200, 950, 50, false)] // still 80%
    [InlineData(700, 300, 750, 250, false)] // it was never much better
    [InlineData(70, 30, 900, 100, false)] // too few requests to judge
    [InlineData(700, 300, 900, 99, false)] // too few before to compare with
    [InlineData(700, 300, 0, 0, false)]
    public void Hit_ratio_must_fall_noticeably_with_enough_traffic(double hits, double misses, double hitsBefore, double missesBefore, bool problem)
    {
        var problems = Judge((CacheMetrics.Hits, hits, hitsBefore), (CacheMetrics.Misses, misses, missesBefore));

        if (problem)
            AssertOnly("hit-ratio", Severity.Warning, problems);
        else
            Assert.Empty(problems);
    }

    [Theory]
    [InlineData(5, 2.5, true)]
    [InlineData(4.9, 1.0, false)] // still quick
    [InlineData(9, 5.0, false)] // not twice as slow
    [InlineData(9, null, false)]
    public void Latency_must_double_and_be_noticeable(double now, double? before, bool problem) =>
        Assert.Equal(problem ? ["latency"] : [], Judge((CacheMetrics.LatencyMs, now, before)).Select(p => p.Key));

    [Fact]
    public void Any_error_is_reported() => AssertOnly("errors", Severity.Warning, Judge((CacheMetrics.Errors, 1, 0)));

    [Fact]
    public void Risky_settings()
    {
        AssertOnly("non-tls", Severity.Warning, Judge(Healthy with { NonTlsPortEnabled = true }));
        AssertOnly("old-tls", Severity.Warning, Judge(Healthy with { MinimumTls = "1.0" }));
        AssertOnly("old-tls", Severity.Warning, Judge(Healthy with { MinimumTls = "1.1" }));
        AssertOnly("no-replica", Severity.Info, Judge(Healthy with { Replicas = 0 }));
        AssertOnly("public", Severity.Info, Judge(Healthy with { PublicNetworkAccess = "Enabled" }));
        Assert.Empty(Judge(Healthy with { PublicNetworkAccess = "Enabled", PrivateEndpoints = 1 }));
    }

    [Theory]
    [InlineData("4.0.14", true)]
    [InlineData("5", true)]
    [InlineData("6.0", false)]
    [InlineData("10.1", false)]
    [InlineData("unknown", false)]
    public void Versions_before_6_are_out_of_support(string version, bool problem) =>
        Assert.Equal(problem ? ["old-version"] : [], Judge(Healthy with { Version = version }).Select(p => p.Key));

    [Fact]
    public void Several_problems_are_all_listed_and_the_worst_stands_out()
    {
        var problems = CacheRules.Judge(Healthy with { Replicas = 0 }, Metrics((CacheMetrics.UsedMemoryPercent, 95, null), (CacheMetrics.Errors, 2, null)));

        Assert.Equal(["memory-full", "errors", "no-replica"], problems.Select(p => p.Key));
        Assert.Equal(Severity.Error, new CacheView(Healthy, ResourceMetrics.None, problems).Worst);
        Assert.Null(new CacheView(Healthy, ResourceMetrics.None, []).Worst);
    }

    [Fact]
    public void Hit_ratio_needs_both_figures_and_some_traffic()
    {
        Assert.Equal(0.75, CacheRules.HitRatio(75, 25));
        Assert.Null(CacheRules.HitRatio(null, 25));
        Assert.Null(CacheRules.HitRatio(75, null));
        Assert.Null(CacheRules.HitRatio(0, 0));
    }
}
