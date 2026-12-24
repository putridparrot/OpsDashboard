using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Plugins.Redis.Tests;

public class RedisErrorsTests
{
    private static string Rule(string message, params string[] types) =>
        new ExplanationEngine(RedisErrors.All).Explain(new ProblemContext("Reading Redis", message) { ErrorTypes = types }).RuleId;

    [Theory]
    [InlineData("NOAUTH Authentication required.", "redis.auth")]
    [InlineData("WRONGPASS invalid username-password pair or user is disabled.", "redis.auth")]
    [InlineData("NOPERM this user has no permissions to run the 'slowlog|get' command", "redis.noperm")]
    [InlineData("ERR unknown command 'CONFIG', with args beginning with: 'GET'", "redis.unknown-command")]
    [InlineData("Timeout performing GET cart (5000ms), inst: 0, qs: 40, in: 0", "redis.timeout")]
    [InlineData("It was not possible to connect to the redis server(s).", "redis.unreachable")]
    [InlineData("No connection is active/available to service this operation: GET cart", "redis.unreachable")]
    [InlineData("CLUSTERDOWN Hash slot not served", "redis.cluster")]
    [InlineData("MOVED 3999 10.0.0.5:6381", "redis.cluster")]
    [InlineData("CROSSSLOT Keys in request don't hash to the same slot", "redis.cluster")]
    [InlineData("OOM command not allowed when used memory > 'maxmemory'.", "redis.oom")]
    public void Redis_messages_are_explained(string message, string rule) => Assert.Equal(rule, Rule(message));

    [Fact]
    public void Exception_types_are_enough()
    {
        Assert.Equal("redis.timeout", Rule("something", "RedisTimeoutException"));
        Assert.Equal("redis.unreachable", Rule("something", "RedisConnectionException"));
    }

    [Fact]
    public void A_failed_sign_in_is_not_called_unreachable() =>
        Assert.Equal("redis.auth", Rule("It was not possible to connect to the redis server(s). WRONGPASS invalid username-password pair", "RedisConnectionException"));

    /// <summary>These rules see every error in the app, before the general ones.</summary>
    [Theory]
    [InlineData("The resource has been removed.")]
    [InlineData("The subscription was moved to another directory.")]
    [InlineData("The request was throttled.")]
    public void Errors_from_elsewhere_are_left_alone(string message) => Assert.Equal("core.unrecognised", Rule(message));
}
