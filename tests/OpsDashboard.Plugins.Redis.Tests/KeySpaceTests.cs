namespace OpsDashboard.Plugins.Redis.Tests;

public class KeySpaceTests
{
    private static KeySample Key(string key, long ttl = -1, long? bytes = null, string type = "string") => new(key, type, ttl, bytes);

    [Fact]
    public void Keys_are_summed_by_prefix_most_first()
    {
        var summary = KeySpaceSummary.Build([Key("plain"), Key("user:1", bytes: 10), Key("user:2", bytes: 5), Key("shop:cart:1"), Key("shop:cart:2:items"), Key("shop:cart:3")], 100, false);

        Assert.Equal([("shop:cart:*", 3, 0L), ("user:*", 2, 15L), ("(no prefix)", 1, 0L)], summary.Prefixes);
        Assert.Equal((6, 100L, false), (summary.Sampled, summary.TotalKeys, summary.Complete));
    }

    [Theory]
    [InlineData(-1, "no expiry")]
    [InlineData(0, "under 1 hour")]
    [InlineData(3_599_999, "under 1 hour")]
    [InlineData(3_600_000, "1 hour to 1 day")]
    [InlineData(86_400_000, "over 1 day")]
    public void Each_key_falls_in_one_expiry_bucket(long ttl, string bucket)
    {
        var ttls = KeySpaceSummary.Build([Key("k", ttl)], 1, true).Ttls;

        Assert.Equal(4, ttls.Count); // empty ones are listed too
        Assert.Equal(bucket, Assert.Single(ttls, t => t.Keys == 1).Bucket);
    }

    [Fact]
    public void The_biggest_keys_are_only_those_measured()
    {
        var summary = KeySpaceSummary.Build([Key("a", bytes: 1), Key("unknown"), Key("b", bytes: 9)], 3, true);

        Assert.Equal(["b", "a"], summary.Biggest.Select(k => k.Key));
    }

    [Fact]
    public void Types_are_counted() =>
        Assert.Equal([("hash", 2), ("string", 1)], KeySpaceSummary.Build([Key("a"), Key("b", type: "hash"), Key("c", type: "hash")], 3, true).Types);

    [Fact]
    public void An_empty_cache_has_an_empty_summary()
    {
        var summary = KeySpaceSummary.Build([], 0, true);

        Assert.Empty(summary.Prefixes);
        Assert.All(summary.Ttls, t => Assert.Equal(0, t.Keys));
    }
}
