namespace OpsDashboard.Plugins.Redis;

/// <summary>
/// The only commands this app ever sends to Redis. Everything goes through <see cref="Check"/>, so nothing that
/// writes, deletes, blocks the server (KEYS, MONITOR) or reads values (GET, HGETALL…) can be sent by mistake.
/// </summary>
public static class RedisReadOnly
{
    private static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PING", "INFO", "ROLE", "TIME", "DBSIZE", "SCAN", "TYPE", "TTL", "PTTL",
        "SLOWLOG GET", "SLOWLOG LEN", "LATENCY LATEST", "CLIENT LIST", "CLIENT INFO",
        "PUBSUB CHANNELS", "PUBSUB NUMSUB", "PUBSUB NUMPAT", "CONFIG GET", "MEMORY USAGE",
    };

    /// <summary>Commands with a sub-command, which is part of what's allowed.</summary>
    private static readonly HashSet<string> Containers = new(StringComparer.OrdinalIgnoreCase) { "SLOWLOG", "LATENCY", "CLIENT", "PUBSUB", "CONFIG", "MEMORY" };

    public static bool IsAllowed(string command, IReadOnlyList<object> args) =>
        Commands.Contains(Containers.Contains(command) && args.Count > 0 ? $"{command} {args[0]}" : command);

    /// <exception cref="InvalidOperationException">The command isn't on the read-only list.</exception>
    public static void Check(string command, IReadOnlyList<object> args)
    {
        if (!IsAllowed(command, args))
            throw new InvalidOperationException($"\"{command}{(args.Count > 0 && Containers.Contains(command) ? " " + args[0] : "")}\" isn't on the read-only list, so it wasn't sent.");
    }

    /// <summary>Commands disabled in the client itself as a second safety net.</summary>
    public static readonly HashSet<string> Disabled = new(StringComparer.OrdinalIgnoreCase)
    {
        "FLUSHALL", "FLUSHDB", "KEYS", "MONITOR", "SHUTDOWN", "DEBUG", "SAVE", "BGSAVE", "BGREWRITEAOF",
        "REPLICAOF", "SLAVEOF", "MIGRATE", "SCRIPT", "EVAL", "EVALSHA", "FUNCTION", "SWAPDB", "FAILOVER",
    };
}
