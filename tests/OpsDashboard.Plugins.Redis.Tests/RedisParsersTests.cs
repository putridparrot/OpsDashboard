namespace OpsDashboard.Plugins.Redis.Tests;

public class RedisParsersTests
{
    [Fact]
    public void Info_is_read_from_its_sections()
    {
        var info = RedisInfo.Parse("# Server\r\nredis_version:7.2.4\r\n\r\n# Memory\r\nused_memory:1048576\r\nmem_fragmentation_ratio:1.25\r\nexecutable:C:/redis/redis-server\r\naof_enabled:1\r\n");

        Assert.Equal(("7.2.4", 1048576L, 1.25, true), (info.Version, info.UsedMemory, info.Fragmentation, info.Aof));
        Assert.Equal("C:/redis/redis-server", info["executable"]); // only the first colon separates
        Assert.Equal("7.2.4", info["REDIS_VERSION"]);
    }

    [Fact]
    public void Info_that_is_missing_has_safe_defaults()
    {
        var info = RedisInfo.Parse("");

        Assert.Equal((null, "standalone", "?", 0L), (info.Version, info.Mode, info.Role, info.Clients));
        Assert.Empty(info.Keyspace);
    }

    [Fact]
    public void Keyspace_lists_each_database()
    {
        var info = RedisInfo.Parse("db1:keys=5,expires=0,avg_ttl=0\ndb0:keys=12,expires=3,avg_ttl=100\ndbsize_hint:none");

        Assert.Equal([("db0", 12L, 3L), ("db1", 5L, 0L)], info.Keyspace);
    }

    [Fact]
    public void Slowlog_drops_everything_after_the_key()
    {
        var slow = Assert.Single(RedisParsers.Slowlog([(7, 1_700_000_000, 12_500, ["set", "user:1", "a secret value"], "10.0.0.4:5000", "web")]));

        Assert.Equal((7L, 12.5, "SET", "user:1", "web (10.0.0.4:5000)"), (slow.Id, slow.DurationMs, slow.Command, slow.Key, slow.Client));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), slow.At);
        Assert.DoesNotContain("secret", slow.ToString());
    }

    [Fact]
    public void Slowlog_is_slowest_first_and_copes_with_missing_parts()
    {
        var slow = RedisParsers.Slowlog([(1, 0, 1_000, ["PING"], "10.0.0.4:1", ""), (2, 0, 9_000, [], null, null), (3, 0, 5_000, ["GET", new string('k', 200)], null, null)]);

        Assert.Equal([2L, 3L, 1L], slow.Select(s => s.Id));
        Assert.Equal(("?", null, null), (slow[0].Command, slow[0].Key, slow[0].Client));
        Assert.Equal(80, slow[1].Key!.Length);
        Assert.EndsWith("…", slow[1].Key);
        Assert.Equal((null, "10.0.0.4:1"), (slow[2].Key, slow[2].Client));
    }

    [Fact]
    public void Clients_are_grouped_by_name_and_address()
    {
        var groups = RedisParsers.Clients(
            "id=1 addr=10.0.0.4:5001 laddr=10.0.0.9:6379 name=web age=30 sub=0 psub=0 cmd=get\n" +
            "id=2 addr=10.0.0.4:5002 name=web age=90 sub=1 psub=0 cmd=subscribe\n" +
            "id=3 addr=[::1]:5003 name= age=5 sub=0 psub=0 cmd=NULL\n");

        Assert.Equal(2, groups.Count);
        var web = groups[0];
        Assert.Equal(("web", "10.0.0.4", 2, 1, 90L), (web.Name, web.Address, web.Count, web.Subscribers, web.OldestAgeSeconds));
        Assert.Equal(["get", "subscribe"], web.Commands);
        Assert.Equal(("(no name)", "[::1]"), (groups[1].Name, groups[1].Address));
        Assert.Empty(groups[1].Commands);
    }

    [Fact]
    public void The_same_name_on_another_address_is_another_group() =>
        Assert.Equal(2, RedisParsers.Clients("addr=10.0.0.4:1 name=web\naddr=10.0.0.5:1 name=web").Count);

    [Fact]
    public void Latency_events_are_worst_first() =>
        Assert.Equal(["fork", "command"], RedisParsers.Latency([("command", 0, 90, 100), ("fork", 0, 10, 400)]).Select(e => e.Event));

    [Theory]
    [InlineData(512, "512 B")]
    [InlineData(2048, "2 KB")]
    [InlineData(5L << 20, "5 MB")]
    [InlineData(3L << 30, "3 GB")]
    public void Bytes_are_readable(long bytes, string expected) => Assert.Equal(expected, RedisRules.Bytes(bytes));
}
