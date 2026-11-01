using System.Collections.Concurrent;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Managed;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using StackExchange.Redis;

namespace OpsDashboard.Plugins.Redis;

/// <summary>What one read of a connected Redis showed.</summary>
public sealed record RedisSnapshot(
    RedisInfo Info,
    IReadOnlyList<SlowCommand> Slow,
    IReadOnlyList<ClientGroup> Clients,
    IReadOnlyList<LatencyEvent> Latency,
    IReadOnlyDictionary<string, long> Channels,
    IReadOnlyList<ManagedProblem> Problems,
    IReadOnlyList<BlindSpot> BlindSpots,
    int Servers,
    DateTimeOffset At);

/// <summary>A live, read-only connection to one Redis, signed in with a password or token held only in memory.</summary>
public sealed class RedisSession(RedisTarget target, ConnectionMultiplexer connection, string signedInAs, DateTimeOffset? expiresOn)
{
    public RedisTarget Target => target;
    public string SignedInAs => signedInAs;

    /// <summary>When an identity token expires (reconnect after that).</summary>
    public DateTimeOffset? ExpiresOn => expiresOn;
    public bool IsConnected => connection.IsConnected;
    public RedisSnapshot? Last { get; internal set; }
    public KeySpaceSummary? KeySpace { get; internal set; }

    internal ConnectionMultiplexer Connection => connection;

    /// <summary>The primary (or first) server: in a cluster, figures are from one shard.</summary>
    private IServer Server => connection.GetServers().Where(s => s.IsConnected).OrderBy(s => s.IsReplica).FirstOrDefault()
                              ?? throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "No connection is active");

    internal int ServerCount => connection.GetServers().Count(s => !s.IsReplica);

    /// <summary>The only way a command is sent: anything not on the read-only list is refused here.</summary>
    internal Task<RedisResult> RunAsync(string command, params object[] args)
    {
        RedisReadOnly.Check(command, args);
        return Server.ExecuteAsync(command, args);
    }
}

/// <summary>
/// Open Redis connections for this session. Passwords and tokens live only in these connections (in memory) and are
/// gone when the app closes: they're never written to settings, the database, exports or logs.
/// </summary>
public sealed class RedisConnections(IEnumerable<IDataPlaneTokens> tokens, ExplanationEngine explanations, TimeProvider time) : IAsyncDisposable
{
    public const string AzureRedisAudience = "https://redis.azure.com";
    public const int KeySampleLimit = 10_000;
    private const int ScanCount = 500;
    private const int MemorySampleLimit = 1_000;
    private const int ChannelLimit = 5_000;

    private readonly ConcurrentDictionary<string, RedisSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public IReadOnlyCollection<RedisSession> Sessions => _sessions.Values.ToList();

    public RedisSession? Session(string id) => _sessions.GetValueOrDefault(id);

    public bool CanUseIdentity(RedisTarget target) =>
        target.IdentityAuth && target.Provider is { } p && tokens.Any(t => string.Equals(t.Provider, p, StringComparison.OrdinalIgnoreCase));

    public Task<RedisSession> ConnectWithPasswordAsync(RedisTarget target, string? user, string password, CancellationToken cancellationToken) =>
        ConnectAsync(target, string.IsNullOrWhiteSpace(user) ? null : user.Trim(), password, string.IsNullOrWhiteSpace(user) ? "default user" : user.Trim(), null, cancellationToken);

    /// <summary>Signs in as yourself (e.g. Entra ID for Azure Redis): the user is your object id and the password a token.</summary>
    public async Task<RedisSession> ConnectWithIdentityAsync(RedisTarget target, CancellationToken cancellationToken)
    {
        var source = tokens.First(t => string.Equals(t.Provider, target.Provider, StringComparison.OrdinalIgnoreCase));
        var token = await source.GetAsync(AzureRedisAudience, cancellationToken);
        return await ConnectAsync(target, token.User, token.Token, "you (Entra ID)", token.ExpiresOn, cancellationToken);
    }

    private async Task<RedisSession> ConnectAsync(RedisTarget target, string? user, string secret, string signedInAs, DateTimeOffset? expiresOn, CancellationToken cancellationToken)
    {
        await DisconnectAsync(target.Id);
        var options = new ConfigurationOptions
        {
            EndPoints = { { target.Host, target.Port } },
            Ssl = target.Tls,
            SslHost = target.Tls ? target.Host : null,
            User = user,
            Password = secret,
            ClientName = "OpsDashboard (read-only)",
            AllowAdmin = true, // needed for INFO/SLOWLOG/CLIENT LIST; writes are still refused by RedisReadOnly
            AbortOnConnectFail = true,
            ConnectRetry = 1,
            ConnectTimeout = 8000,
            SyncTimeout = 8000,
            AsyncTimeout = 8000,
            ConfigurationChannel = "",
            TieBreaker = "",
            CommandMap = CommandMap.Create(RedisReadOnly.Disabled, available: false),
        };

        var connection = await ConnectionMultiplexer.ConnectAsync(options).WaitAsync(cancellationToken);
        var session = new RedisSession(target, connection, signedInAs, expiresOn);
        _sessions[target.Id] = session;
        Changed?.Invoke();
        return session;
    }

    public async Task DisconnectAsync(string id)
    {
        if (_sessions.TryRemove(id, out var session))
        {
            await session.Connection.CloseAsync();
            await session.Connection.DisposeAsync();
            Changed?.Invoke();
        }
    }

    /// <summary>INFO, slow commands, clients, latency and pub/sub channels. Each part that fails becomes a blind spot.</summary>
    public async Task<RedisSnapshot> ReadAsync(RedisSession session, CancellationToken cancellationToken)
    {
        var blindSpots = new List<BlindSpot>();
        async Task<T> Part<T>(string what, Func<Task<T>> read, T fallback)
        {
            try
            {
                return await read().WaitAsync(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var why = explanations.Explain(ex, $"Reading {what} from Redis", target: session.Target.Name);
                blindSpots.Add(new BlindSpot("Redis", $"{session.Target.Name}: {what}", why.Summary, why));
                return fallback;
            }
        }

        var info = await Part("INFO", async () => RedisInfo.Parse((string?)await session.RunAsync("INFO") ?? ""), new RedisInfo(new Dictionary<string, string>()));
        var slow = await Part("slow commands", async () => RedisParsers.Slowlog(SlowlogEntries(await session.RunAsync("SLOWLOG", "GET", 128))), []);
        var clients = await Part("clients", async () => RedisParsers.Clients((string?)await session.RunAsync("CLIENT", "LIST") ?? ""), []);
        var latency = await Part("latency events", async () => RedisParsers.Latency(LatencyEntries(await session.RunAsync("LATENCY", "LATEST"))), []);
        var channels = await Part("pub/sub channels", () => ChannelsAsync(session), new Dictionary<string, long>());

        var servers = session.ServerCount;
        if (servers > 1)
            blindSpots.Add(new BlindSpot("Redis", $"{session.Target.Name}: other shards", $"This is a cluster of {servers} shards; figures are from one of them."));

        var snapshot = new RedisSnapshot(info, slow, clients, latency, channels, RedisRules.Judge(session.Target.Name, info, slow), blindSpots, servers, time.GetUtcNow());
        session.Last = snapshot;
        Changed?.Invoke();
        return snapshot;
    }

    /// <summary>
    /// A bounded SCAN sample: key names, types, TTLs and sizes. Never reads values. Run on demand only; cancellable.
    /// </summary>
    public async Task<KeySpaceSummary> KeySpaceAsync(RedisSession session, CancellationToken cancellationToken)
    {
        var total = (long)await session.RunAsync("DBSIZE");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var cursor = "0";
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = (RedisResult[])(await session.RunAsync("SCAN", cursor, "COUNT", ScanCount))!;
            cursor = (string)page[0]!;
            foreach (var key in (RedisResult[])page[1]!)
                names.Add((string)key!);
        }
        while (cursor != "0" && names.Count < KeySampleLimit);

        var keys = names.Take(KeySampleLimit).ToList();
        var sizeEvery = Math.Max(1, keys.Count / MemorySampleLimit);
        var memoryWorks = true;
        var samples = new List<KeySample>(keys.Count);
        foreach (var chunk in keys.Chunk(ScanCount))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var types = chunk.Select(k => session.RunAsync("TYPE", (RedisKey)k)).ToList();
            var ttls = chunk.Select(k => session.RunAsync("PTTL", (RedisKey)k)).ToList();
            await Task.WhenAll(types.Concat(ttls));
            for (var i = 0; i < chunk.Length; i++)
            {
                long? bytes = null;
                if (memoryWorks && (samples.Count % sizeEvery) == 0)
                {
                    try
                    {
                        bytes = (long?)await session.RunAsync("MEMORY", "USAGE", (RedisKey)chunk[i]);
                    }
                    catch (RedisServerException)
                    {
                        memoryWorks = false; // not offered (older Redis or a managed service): sizes stay blank
                    }
                }
                samples.Add(new KeySample(chunk[i], (string?)types[i].Result ?? "?", (long)ttls[i].Result, bytes));
            }
        }

        var summary = KeySpaceSummary.Build(samples, total, cursor == "0");
        session.KeySpace = summary;
        Changed?.Invoke();
        return summary;
    }

    private static async Task<IReadOnlyDictionary<string, long>> ChannelsAsync(RedisSession session)
    {
        var names = ((RedisResult[])(await session.RunAsync("PUBSUB", "CHANNELS"))!).Select(c => (string)c!).Take(ChannelLimit).ToList();
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var chunk in names.Chunk(200))
        {
            var flat = (RedisResult[])(await session.RunAsync("PUBSUB", ["NUMSUB", .. chunk]))!;
            for (var i = 0; i + 1 < flat.Length; i += 2)
                counts[(string)flat[i]!] = (long)flat[i + 1];
        }
        return counts;
    }

    private static IEnumerable<(long, long, long, IReadOnlyList<string>, string?, string?)> SlowlogEntries(RedisResult result) =>
        ((RedisResult[])result!).Select(r => (RedisResult[])r!).Where(e => e.Length >= 4).Select(e => (
            (long)e[0], (long)e[1], (long)e[2],
            (IReadOnlyList<string>)((RedisResult[])e[3]!).Take(2).Select(a => (string?)a ?? "").ToList(),
            e.Length > 4 ? (string?)e[4] : null,
            e.Length > 5 ? (string?)e[5] : null));

    private static IEnumerable<(string, long, long, long)> LatencyEntries(RedisResult result) =>
        ((RedisResult[])result!).Select(r => (RedisResult[])r!).Where(e => e.Length >= 4).Select(e => ((string?)e[0] ?? "?", (long)e[1], (long)e[2], (long)e[3]));

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _sessions.Keys.ToList())
            await DisconnectAsync(id);
    }
}
