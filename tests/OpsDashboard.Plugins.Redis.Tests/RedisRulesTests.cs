using OpsDashboard.Core.Managed;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Plugins.Redis.Tests;

public class RedisRulesTests
{
    /// <summary>A healthy server; each test changes one thing.</summary>
    private const string Healthy = "maxmemory:1000\nused_memory:100\nmaxmemory_policy:allkeys-lru\nrdb_last_bgsave_status:ok\nmaster_link_status:up\n";

    private static IReadOnlyList<ManagedProblem> Judge(string changes = "", params SlowCommand[] slow) => RedisRules.Judge("cart", RedisInfo.Parse(Healthy + changes), slow);

    private static SlowCommand Slow(double ms, string command = "HGETALL") => new(1, DateTimeOffset.UnixEpoch, ms, command, "k", null);

    [Fact]
    public void A_healthy_cache_has_no_problems() => Assert.Empty(Judge());

    [Theory]
    [InlineData("master_link_status:down", "replication", Severity.Error)]
    [InlineData("rejected_connections:3", "rejected", Severity.Warning)]
    [InlineData("used_memory:800", "memory", Severity.Warning)]
    [InlineData("used_memory:900", "memory", Severity.Error)]
    [InlineData("maxmemory:0", "no-limit", Severity.Info)]
    [InlineData("rdb_last_bgsave_status:err", "persistence", Severity.Warning)]
    [InlineData("maxmemory_policy:noeviction", "noeviction", Severity.Info)]
    public void One_thing_wrong_is_one_problem(string change, string key, Severity severity)
    {
        var problem = Assert.Single(Judge(change));

        Assert.Equal((key, severity, $"redis.{key}"), (problem.Key, problem.Severity, problem.Why.RuleId));
        Assert.Contains("cart", problem.Title);
    }

    [Fact]
    public void Memory_under_80_percent_is_fine() => Assert.Empty(Judge("used_memory:799"));

    [Fact]
    public void Fragmentation_counts_only_when_there_is_enough_data()
    {
        Assert.Empty(Judge("mem_fragmentation_ratio:4"));
        Assert.Equal("fragmentation", Assert.Single(Judge("mem_fragmentation_ratio:1.6\nused_memory:209715200\nmaxmemory:1073741824")).Key);
    }

    [Fact]
    public void Slow_commands_need_five_of_10_ms_or_more()
    {
        Assert.Empty(Judge("", Slow(10), Slow(10), Slow(10), Slow(10), Slow(9.9)));

        var problem = Assert.Single(Judge("", Slow(10), Slow(20), Slow(30), Slow(40), Slow(50, "KEYS")));
        Assert.Equal("slow", problem.Key);
        Assert.Contains("HGETALL ×4, KEYS ×1", problem.Why.LikelyCause);
    }

    [Fact]
    public void Nothing_is_claimed_when_INFO_could_not_be_read() => Assert.Empty(RedisRules.Judge("cart", RedisInfo.Parse(""), []));
}
