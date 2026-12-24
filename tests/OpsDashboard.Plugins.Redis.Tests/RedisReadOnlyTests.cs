namespace OpsDashboard.Plugins.Redis.Tests;

/// <summary>The app must never change a cache, read a value or block the server.</summary>
public class RedisReadOnlyTests
{
    [Theory]
    [InlineData("INFO")]
    [InlineData("info")]
    [InlineData("DBSIZE")]
    [InlineData("SCAN", "0", "COUNT", 500)]
    [InlineData("SLOWLOG", "GET", 128)]
    [InlineData("client", "list")]
    [InlineData("MEMORY", "USAGE", "key")]
    public void What_the_pages_need_is_allowed(string command, params object[] args) => RedisReadOnly.Check(command, args);

    [Theory]
    [InlineData("GET", "key")]
    [InlineData("HGETALL", "key")]
    [InlineData("DUMP", "key")]
    [InlineData("SET", "key", "value")]
    [InlineData("DEL", "key")]
    [InlineData("EXPIRE", "key", 1)]
    [InlineData("PUBLISH", "channel", "message")]
    [InlineData("KEYS", "*")]
    [InlineData("MONITOR")]
    [InlineData("FLUSHALL")]
    [InlineData("EVAL", "return 1", 0)]
    [InlineData("SLOWLOG", "RESET")]
    [InlineData("CLIENT", "KILL", "id")]
    [InlineData("CONFIG", "SET", "maxmemory", "0")]
    [InlineData("CONFIG", "GET", "requirepass")] // would read the password
    [InlineData("LATENCY", "RESET")]
    [InlineData("MEMORY", "PURGE")]
    [InlineData("CLIENT")]
    [InlineData("")]
    public void Anything_else_is_refused(string command, params object[] args)
    {
        Assert.False(RedisReadOnly.IsAllowed(command, args));
        Assert.Throws<InvalidOperationException>(() => RedisReadOnly.Check(command, args));
    }

    [Fact]
    public void The_refusal_names_the_command_but_not_its_arguments()
    {
        var error = Assert.Throws<InvalidOperationException>(() => RedisReadOnly.Check("SET", ["key", "a secret value"]));

        Assert.Contains("SET", error.Message);
        Assert.DoesNotContain("secret", error.Message);
        Assert.Contains("CONFIG SET", Assert.Throws<InvalidOperationException>(() => RedisReadOnly.Check("CONFIG", ["SET", "requirepass"])).Message);
    }

    [Fact]
    public void Nothing_allowed_is_also_disabled_in_the_client() =>
        Assert.DoesNotContain(RedisReadOnly.Disabled, c => RedisReadOnly.IsAllowed(c, []));
}
