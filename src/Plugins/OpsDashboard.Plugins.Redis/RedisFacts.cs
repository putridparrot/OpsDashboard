using System.Globalization;
using OpsDashboard.Core.Managed;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Plugins.Redis;

/// <summary>What INFO says about a Redis server.</summary>
public sealed record RedisInfo(IReadOnlyDictionary<string, string> Values)
{
    public static RedisInfo Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#')
                continue;
            var colon = line.IndexOf(':');
            if (colon > 0)
                values[line[..colon]] = line[(colon + 1)..];
        }
        return new RedisInfo(values);
    }

    public string? this[string key] => Values.GetValueOrDefault(key);

    public long Long(string key) => long.TryParse(this[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    public double Double(string key) => double.TryParse(this[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    public string? Version => this["redis_version"];
    public string Mode => this["redis_mode"] ?? "standalone";
    public string Role => this["role"] ?? "?";
    public long UsedMemory => Long("used_memory");
    public long MaxMemory => Long("maxmemory");
    public string? Policy => this["maxmemory_policy"];
    public double Fragmentation => Double("mem_fragmentation_ratio");
    public long Clients => Long("connected_clients");
    public long BlockedClients => Long("blocked_clients");
    public long Rejected => Long("rejected_connections");
    public long Evicted => Long("evicted_keys");
    public long Expired => Long("expired_keys");
    public long Hits => Long("keyspace_hits");
    public long Misses => Long("keyspace_misses");
    public long OpsPerSecond => Long("instantaneous_ops_per_sec");
    public long UptimeSeconds => Long("uptime_in_seconds");
    public long Replicas => Long("connected_slaves");
    public string? LinkStatus => this["master_link_status"];
    public string? LastSave => this["rdb_last_bgsave_status"];
    public bool Aof => this["aof_enabled"] == "1";
    public long PubSubChannels => Long("pubsub_channels");

    /// <summary>db0 → keys, from "db0:keys=12,expires=3,avg_ttl=0".</summary>
    public IReadOnlyList<(string Db, long Keys, long Expires)> Keyspace =>
        Values.Where(v => v.Key.StartsWith("db", StringComparison.OrdinalIgnoreCase) && v.Value.Contains("keys="))
            .Select(v =>
            {
                var parts = v.Value.Split(',').Select(p => p.Split('=')).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
                return (v.Key, long.Parse(parts.GetValueOrDefault("keys", "0"), CultureInfo.InvariantCulture), long.Parse(parts.GetValueOrDefault("expires", "0"), CultureInfo.InvariantCulture));
            })
            .OrderBy(d => d.Key)
            .ToList();
}

/// <summary>A slow command, with only its name and key: arguments after the key can be values, so they're dropped.</summary>
public sealed record SlowCommand(long Id, DateTimeOffset At, double DurationMs, string Command, string? Key, string? Client);

/// <summary>Connected clients grouped by name and address.</summary>
public sealed record ClientGroup(string Name, string Address, int Count, int Subscribers, long OldestAgeSeconds, IReadOnlyList<string> Commands);

public sealed record LatencyEvent(string Event, DateTimeOffset At, long LatestMs, long MaxMs);

public static class RedisParsers
{
    /// <param name="entries">Each SLOWLOG GET entry: id, unix time, microseconds, args[], client address, client name.</param>
    public static IReadOnlyList<SlowCommand> Slowlog(IEnumerable<(long Id, long UnixTime, long Micros, IReadOnlyList<string> Args, string? Client, string? Name)> entries) =>
        entries.Select(e => new SlowCommand(e.Id, DateTimeOffset.FromUnixTimeSeconds(e.UnixTime), e.Micros / 1000.0,
                e.Args.Count > 0 ? e.Args[0].ToUpperInvariant() : "?",
                e.Args.Count > 1 ? Shorten(e.Args[1], 80) : null,
                string.IsNullOrEmpty(e.Name) ? e.Client : $"{e.Name} ({e.Client})"))
            .OrderByDescending(s => s.DurationMs)
            .ToList();

    /// <summary>CLIENT LIST lines ("id=1 addr=10.0.0.4:51234 name=web age=30 … sub=0 psub=0 cmd=get") grouped by name and IP.</summary>
    public static IReadOnlyList<ClientGroup> Clients(string clientList) =>
        clientList.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Split(' ').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]))
            .Where(f => f.Count > 0)
            .GroupBy(f => (Name: f.GetValueOrDefault("name") is { Length: > 0 } n ? n : "(no name)", Ip: Ip(f.GetValueOrDefault("addr"))))
            .Select(g => new ClientGroup(g.Key.Name, g.Key.Ip, g.Count(),
                g.Count(f => Num(f, "sub") + Num(f, "psub") > 0),
                g.Max(f => Num(f, "age")),
                g.Select(f => f.GetValueOrDefault("cmd") ?? "").Where(c => c.Length > 0 && c != "NULL").Distinct().Take(5).ToList()))
            .OrderByDescending(g => g.Count)
            .ToList();

    public static IReadOnlyList<LatencyEvent> Latency(IEnumerable<(string Event, long UnixTime, long Latest, long Max)> events) =>
        events.Select(e => new LatencyEvent(e.Event, DateTimeOffset.FromUnixTimeSeconds(e.UnixTime), e.Latest, e.Max)).OrderByDescending(e => e.MaxMs).ToList();

    private static string Ip(string? addr) => addr is null ? "?" : addr.LastIndexOf(':') is var i and > 0 ? addr[..i] : addr;

    private static long Num(Dictionary<string, string> f, string key) => long.TryParse(f.GetValueOrDefault(key), out var v) ? v : 0;

    internal static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

/// <summary>A self-hosted SignalR hub seen on a Redis backplane.</summary>
public sealed record BackplaneHub(string Hub, string FullName, int Servers, int Connections, int Groups, int Users);

/// <summary>
/// ASP.NET Core SignalR's Redis backplane uses channels named "{prefix}{Hub}:all", "…:internal:ack:{server}",
/// "…:connection:{id}", "…:group:{name}", "…:user:{id}". Pure.
/// </summary>
public static class Backplane
{
    private static readonly string[] Markers = [":all", ":internal:", ":connection:", ":group:", ":user:"];

    /// <param name="channels">Channel name → subscriber count (from PUBSUB CHANNELS and NUMSUB).</param>
    public static IReadOnlyList<BackplaneHub> Hubs(IReadOnlyDictionary<string, long> channels)
    {
        var hubs = new Dictionary<string, (HashSet<string> Servers, int Connections, int Groups, int Users, long AllSubscribers)>();
        foreach (var (channel, subscribers) in channels)
        {
            var (at, marker) = Markers.Select(m => (At: Find(channel, m), Marker: m)).Where(x => x.At > 0).OrderBy(x => x.At).FirstOrDefault();
            if (marker is null)
                continue;
            var hub = channel[..at];
            var rest = channel[(at + marker.Length)..];
            var entry = hubs.GetValueOrDefault(hub, ([], 0, 0, 0, 0));
            switch (marker)
            {
                case ":all": entry.AllSubscribers = Math.Max(entry.AllSubscribers, subscribers); break;
                case ":internal:" when rest.StartsWith("ack:", StringComparison.Ordinal) || rest.StartsWith("return:", StringComparison.Ordinal):
                    entry.Servers.Add(rest[(rest.IndexOf(':') + 1)..]);
                    break;
                case ":connection:": entry.Connections++; break;
                case ":group:": entry.Groups++; break;
                case ":user:": entry.Users++; break;
            }
            hubs[hub] = entry;
        }

        return hubs.Select(h => new BackplaneHub(Short(h.Key), h.Key, Math.Max(h.Value.Servers.Count, (int)h.Value.AllSubscribers), h.Value.Connections, h.Value.Groups, h.Value.Users))
            .OrderByDescending(h => h.Connections).ThenBy(h => h.Hub)
            .ToList();
    }

    /// <summary>":all" is always the end of the name, so "cache:allocations" isn't a hub's channel.</summary>
    private static int Find(string channel, string marker) =>
        marker != ":all" ? channel.IndexOf(marker, StringComparison.Ordinal)
        : channel.EndsWith(marker, StringComparison.Ordinal) ? channel.Length - marker.Length : -1;

    /// <summary>"MyApp.Hubs.ChatHub" → "ChatHub" (any channel prefix before it is kept out of the short name).</summary>
    private static string Short(string fullName) => fullName[(fullName.LastIndexOfAny(['.', ':']) + 1)..];
}

/// <summary>Key names, types and TTLs from a bounded SCAN sample: never values.</summary>
public sealed record KeySample(string Key, string Type, long TtlMs, long? Bytes);

public sealed record KeySpaceSummary(
    int Sampled, long TotalKeys, bool Complete,
    IReadOnlyList<(string Prefix, int Keys, long Bytes)> Prefixes,
    IReadOnlyList<(string Type, int Keys)> Types,
    IReadOnlyList<(string Bucket, int Keys)> Ttls,
    IReadOnlyList<KeySample> Biggest)
{
    public static KeySpaceSummary Build(IReadOnlyList<KeySample> keys, long totalKeys, bool complete)
    {
        string Prefix(string key)
        {
            var parts = key.Split(':');
            return parts.Length switch { 1 => "(no prefix)", 2 => parts[0] + ":*", _ => $"{parts[0]}:{parts[1]}:*" };
        }

        string Bucket(long ttl) => ttl switch
        {
            < 0 => "no expiry",
            < 3_600_000 => "under 1 hour",
            < 86_400_000 => "1 hour to 1 day",
            _ => "over 1 day",
        };

        return new KeySpaceSummary(keys.Count, totalKeys, complete,
            keys.GroupBy(k => Prefix(k.Key)).Select(g => (g.Key, g.Count(), g.Sum(k => k.Bytes ?? 0))).OrderByDescending(p => p.Item2).Take(25).ToList(),
            keys.GroupBy(k => k.Type).Select(g => (g.Key, g.Count())).OrderByDescending(t => t.Item2).ToList(),
            new[] { "no expiry", "under 1 hour", "1 hour to 1 day", "over 1 day" }.Select(b => (b, keys.Count(k => Bucket(k.TtlMs) == b))).ToList(),
            keys.Where(k => k.Bytes is not null).OrderByDescending(k => k.Bytes).Take(10).ToList());
    }
}

/// <summary>What's wrong, from INFO and the slowlog. Pure, so it's unit tested.</summary>
public static class RedisRules
{
    public static IReadOnlyList<ManagedProblem> Judge(string name, RedisInfo info, IReadOnlyList<SlowCommand> slow)
    {
        var problems = new List<ManagedProblem>();
        void Add(string key, Severity severity, string title, string summary, string cause, params string[] check) =>
            problems.Add(new ManagedProblem(key, severity, title, new Explanation($"redis.{key}", summary, cause, check)));

        if (info.LinkStatus is "down")
            Add("replication", Severity.Error, $"{name} replica lost its primary", "Replication broken",
                "This replica's link to its primary is down, so it's serving stale data.", "Check the primary is up and reachable from the replica.");

        if (info.Rejected > 0)
            Add("rejected", Severity.Warning, $"{name} rejected {info.Rejected:N0} connections", "Connections rejected",
                "Redis refused connections since it started, usually because maxclients was reached.", "Check apps share connections instead of opening many.");

        if (info.MaxMemory > 0 && (double)info.UsedMemory / info.MaxMemory is var used and >= 0.8)
            Add("memory", used >= 0.9 ? Severity.Error : Severity.Warning, $"{name} is {used:P0} of its memory limit", "Memory getting full",
                $"Using {Bytes(info.UsedMemory)} of {Bytes(info.MaxMemory)} (policy {info.Policy}).", "Run the key-space summary to see what's taking the space.");
        else if (info["maxmemory"] is "0") // not when it's missing, e.g. INFO was refused
            Add("no-limit", Severity.Info, $"{name} has no memory limit", "No maxmemory",
                "maxmemory is 0, so Redis can grow until the host runs out of RAM and the process is killed.", "Set maxmemory and an eviction policy.");

        if (info.Fragmentation > 1.5 && info.UsedMemory > 100L * 1024 * 1024)
            Add("fragmentation", Severity.Warning, $"{name} memory is fragmented ({info.Fragmentation:0.##}×)", "Memory fragmentation",
                "Redis holds much more memory from the OS than its data needs, usually after many keys of varying sizes were deleted.", "Enable active defragmentation, or restart during quiet time.");

        if (info.LastSave is "err")
            Add("persistence", Severity.Warning, $"{name} failed its last snapshot", "Snapshot failed",
                "The last RDB save failed, so a restart would lose recent data.", "Check disk space and the server log.");

        var slowOnes = slow.Where(s => s.DurationMs >= 10).ToList();
        if (slowOnes.Count >= 5)
            Add("slow", Severity.Warning, $"{name} has {slowOnes.Count} slow commands", "Slow commands",
                $"Commands taking 10 ms or more block every other client meanwhile. Most common: {string.Join(", ", slowOnes.GroupBy(s => s.Command).OrderByDescending(g => g.Count()).Take(3).Select(g => $"{g.Key} ×{g.Count()}"))}.",
                "Avoid KEYS, large HGETALL/SMEMBERS/LRANGE and big values.", "Split large keys.");

        if (info.Policy is "noeviction")
            Add("noeviction", Severity.Info, $"{name} never evicts", "No eviction",
                "With the noeviction policy, writes fail with OOM errors once memory is full.", "Fine for a store that must not lose data; for a cache use an LRU/LFU policy.");

        return problems;
    }

    public static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes} B",
    };
}
