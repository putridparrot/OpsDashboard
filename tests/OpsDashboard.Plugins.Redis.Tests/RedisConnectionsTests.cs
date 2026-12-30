using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Providers;
using static OpsDashboard.Plugins.Redis.Tests.FakeRedis;

namespace OpsDashboard.Plugins.Redis.Tests;

/// <summary>The real client against a fake server on this machine.</summary>
public sealed class RedisConnectionsTests : IAsyncDisposable
{
    private readonly FakeRedis _server = new();
    private readonly RedisConnections _connections = new([new Tokens()], new ExplanationEngine(RedisErrors.All), TimeProvider.System);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _connections.DisposeAsync();
        await _server.DisposeAsync();
    }

    private Task<RedisSession> ConnectAsync() => _connections.ConnectWithPasswordAsync(_server.Target, null, "pw", Cancel);

    private void AnswerEverything()
    {
        _server.Replies["SLOWLOG GET"] = _ => Array(Array(Number(1), Number(1_700_000_000), Number(15_000), Array(Bulk("SET"), Bulk("user:1"), Bulk("a secret value")), Bulk("10.0.0.4:5000"), Bulk("web")));
        _server.Replies["CLIENT LIST"] = _ => Bulk("id=1 addr=10.0.0.4:5000 name=web age=3 sub=0 psub=0 cmd=get\n");
        _server.Replies["LATENCY LATEST"] = _ => Array(Array(Bulk("fork"), Number(1_700_000_000), Number(5), Number(40)));
        _server.Replies["PUBSUB CHANNELS"] = _ => Array(Bulk("App.ChatHub:all"));
        _server.Replies["PUBSUB NUMSUB"] = c => Array(Bulk(c[2]), Number(2));
    }

    [Fact]
    public async Task A_read_shows_every_part()
    {
        AnswerEverything();
        var session = await ConnectAsync();

        var read = await _connections.ReadAsync(session, Cancel);

        Assert.Empty(read.BlindSpots);
        Assert.Equal(("7.2.4", 1), (read.Info.Version, read.Servers));
        Assert.Equal(("SET", "user:1", 15.0), (read.Slow[0].Command, read.Slow[0].Key, read.Slow[0].DurationMs));
        Assert.Equal("web", Assert.Single(read.Clients).Name);
        Assert.Equal(40, Assert.Single(read.Latency).MaxMs);
        Assert.Equal(2, read.Channels["App.ChatHub:all"]);
        Assert.Contains(read.Problems, p => p.Key == "memory"); // 95% used
        Assert.Same(read, session.Last);
    }

    [Fact]
    public async Task A_part_that_is_refused_is_a_blind_spot_and_the_rest_still_shows()
    {
        AnswerEverything();
        _server.Replies["SLOWLOG GET"] = _ => "-NOPERM this user has no permissions to run the 'slowlog|get' command\r\n";
        _server.Replies.TryRemove("LATENCY LATEST", out _);

        var read = await _connections.ReadAsync(await ConnectAsync(), Cancel);

        Assert.Equal(["fake: slow commands", "fake: latency events"], read.BlindSpots.Select(b => b.What));
        Assert.Equal(["redis.noperm", "redis.unknown-command"], read.BlindSpots.Select(b => b.Explanation!.RuleId));
        Assert.Empty(read.Slow);
        Assert.Single(read.Clients);
    }

    [Fact]
    public async Task No_problem_is_claimed_when_INFO_is_refused()
    {
        AnswerEverything();
        var session = await ConnectAsync();
        _server.Replies["INFO"] = _ => "-NOPERM this user has no permissions to run the 'info' command\r\n";

        var read = await _connections.ReadAsync(session, Cancel);

        Assert.Equal("fake: INFO", Assert.Single(read.BlindSpots).What);
        Assert.Empty(read.Problems);
    }

    [Fact]
    public async Task The_key_space_follows_every_page_and_counts_a_repeated_key_once()
    {
        ServeKeys();

        var summary = await _connections.KeySpaceAsync(await ConnectAsync(), Cancel);

        Assert.Equal((3, 3L, true), (summary.Sampled, summary.TotalKeys, summary.Complete));
        Assert.Equal([("user:*", 2, 128L), ("cart:*", 1, 64L)], summary.Prefixes);
        Assert.Equal([("hash", 3)], summary.Types);
        Assert.Equal(3, summary.Ttls.Single(t => t.Bucket == "under 1 hour").Keys);
    }

    [Fact]
    public async Task Sizes_stay_blank_where_they_are_not_offered_and_are_asked_for_once()
    {
        ServeKeys();
        _server.Replies.TryRemove("MEMORY USAGE", out _);

        var summary = await _connections.KeySpaceAsync(await ConnectAsync(), Cancel);

        Assert.Equal(3, summary.Sampled);
        Assert.Empty(summary.Biggest);
        Assert.Single(_server.Received, c => c[0] == "MEMORY");
    }

    /// <summary>What the client library sends by itself to sign in and look at the server, on each of its two connections.</summary>
    private static readonly HashSet<string> SignIn =
    [
        "AUTH", "CLIENT SETNAME", "CLIENT SETINFO", "CLIENT ID", "CONFIG GET", "SENTINEL MASTERS", "CLUSTER NODES", "ECHO",
    ];

    private static bool IsSignIn(string[] c) => SignIn.Contains(c[0]) || (c.Length > 1 && SignIn.Contains($"{c[0]} {c[1]}"));

    [Fact]
    public async Task Only_read_only_commands_are_sent()
    {
        AnswerEverything();
        ServeKeys();
        var session = await ConnectAsync();

        await _connections.ReadAsync(session, Cancel);
        await _connections.KeySpaceAsync(session, Cancel);

        // The second connection signs in in the background, so its commands can arrive at any point: they're named, not cleared.
        Assert.Contains(_server.Received, c => c[0] == "SLOWLOG");
        Assert.Contains(_server.Received, c => c[0] == "SCAN");
        Assert.All(_server.Received, c => Assert.True(IsSignIn(c) || RedisReadOnly.IsAllowed(c[0], c[1..]), string.Join(' ', c)));
    }

    [Fact]
    public async Task A_command_off_the_list_never_reaches_the_server()
    {
        var session = await ConnectAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync("GET", "user:1"));

        Assert.DoesNotContain(_server.Received, c => c[0] == "GET");
    }

    [Fact]
    public async Task Connecting_and_disconnecting_are_announced()
    {
        var changes = 0;
        _connections.Changed += () => changes++;

        var session = await ConnectAsync();
        Assert.Same(session, _connections.Session("FAKE"));
        Assert.Equal(("default user", 1), (session.SignedInAs, changes));

        await _connections.DisconnectAsync("fake");
        Assert.Null(_connections.Session("fake"));
        Assert.Equal((false, 2), (session.IsConnected, changes));

        await _connections.DisconnectAsync("fake"); // already gone
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Connecting_again_replaces_the_session()
    {
        var first = await ConnectAsync();
        var second = await _connections.ConnectWithPasswordAsync(_server.Target, " reader ", "pw", Cancel);

        Assert.False(first.IsConnected);
        Assert.Same(second, Assert.Single(_connections.Sessions));
        Assert.Equal("reader", second.SignedInAs);
        Assert.Contains(_server.Received, c => c is ["AUTH", "reader", "pw"]);
    }

    [Fact]
    public async Task A_wrong_password_leaves_no_session_and_is_explained()
    {
        _server.Replies["AUTH"] = _ => "-WRONGPASS invalid username-password pair or user is disabled.\r\n";

        var error = await Assert.ThrowsAnyAsync<Exception>(ConnectAsync);

        Assert.Empty(_connections.Sessions);
        Assert.Equal("redis.auth", new ExplanationEngine(RedisErrors.All).Explain(error, "Connecting to Redis").RuleId);
    }

    [Fact]
    public async Task Signing_in_as_yourself_uses_a_short_lived_token()
    {
        var target = _server.Target with { Provider = "Azure", IdentityAuth = true };

        Assert.True(_connections.CanUseIdentity(target));
        var session = await _connections.ConnectWithIdentityAsync(target, Cancel);

        Assert.Equal(Tokens.Expires, session.ExpiresOn);
        Assert.Contains(_server.Received, c => c is ["AUTH", "object-id", "token for " + RedisConnections.AzureRedisAudience]);
    }

    [Fact]
    public void Identity_sign_in_needs_the_cache_and_a_provider_to_offer_it()
    {
        Assert.False(_connections.CanUseIdentity(_server.Target with { Provider = "azure" }));
        Assert.False(_connections.CanUseIdentity(_server.Target with { IdentityAuth = true }));
        Assert.False(_connections.CanUseIdentity(_server.Target with { Provider = "aws", IdentityAuth = true }));
    }

    /// <summary>Three keys over two pages, one of them on both.</summary>
    private void ServeKeys()
    {
        _server.Replies["DBSIZE"] = _ => Number(3);
        _server.Replies["SCAN"] = c => c[1] == "0"
            ? Array(Bulk("17"), Array(Bulk("user:1"), Bulk("user:2")))
            : Array(Bulk("0"), Array(Bulk("user:2"), Bulk("cart:1")));
        _server.Replies["TYPE"] = _ => "+hash\r\n";
        _server.Replies["PTTL"] = _ => Number(60_000);
        _server.Replies["MEMORY USAGE"] = _ => Number(64);
    }

    private sealed class Tokens : IDataPlaneTokens
    {
        public static readonly DateTimeOffset Expires = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public string Provider => "azure";

        public Task<DataPlaneToken> GetAsync(string audience, CancellationToken cancellationToken) =>
            Task.FromResult(new DataPlaneToken("object-id", $"token for {audience}", Expires));
    }
}
