using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Plugins.Redis;

/// <summary>Explanations for Redis client errors (from this app, or found in your apps' exceptions).</summary>
public static class RedisErrors
{
    public const int Order = 150;

    private static PatternRule Rule(string id, Func<ProblemContext, bool> matches, Func<ProblemContext, Explanation> explain) => new(id, Order, matches, explain);

    public static IReadOnlyList<IExplanationRule> All { get; } =
    [
        Rule("redis.auth",
            p => p.MessageContains("NOAUTH") || p.MessageContains("WRONGPASS") || p.MessageContains("invalid username-password") || p.MessageContains("AuthenticationFailure"),
            _ => new Explanation("redis.auth", "Redis rejected the sign-in",
                "The user name or password (or access token) wasn't accepted.",
                ["Check the access key / password, and the user (\"default\" unless ACLs are used).",
                 "Azure with Entra sign-in: you need a data access policy (e.g. Data Reader) assigned to your user on the cache."])),

        Rule("redis.noperm",
            p => p.MessageContains("NOPERM"),
            _ => new Explanation("redis.noperm", "Not allowed by Redis ACL",
                "The user is signed in but its ACL doesn't allow this command.",
                ["A read-only ACL for this app needs: +ping +info +role +dbsize +scan +type +ttl +pttl +slowlog|get +latency|latest +client|list +pubsub|channels +pubsub|numsub +memory|usage"])),

        Rule("redis.unknown-command",
            p => p.MessageContains("unknown command") || p.MessageContains("ERR unknown subcommand"),
            _ => new Explanation("redis.unknown-command", "Command not available",
                "This Redis (or managed service) doesn't offer the command; managed services often block admin commands such as CONFIG.",
                ["Nothing to fix: that detail just isn't shown for this cache."])),

        Rule("redis.timeout",
            p => p.HasErrorType("RedisTimeoutException") || p.MessageContains("Timeout performing"),
            p => new Explanation("redis.timeout", "Redis call timed out",
                "A command didn't get an answer in time. In StackExchange.Redis timeout messages: qs = commands waiting for a reply (high means Redis or the network is slow), in = bytes received but not yet processed (high means the client is busy), busy/min worker threads show thread-pool starvation.",
                ["Check Redis server load and slow commands.", "Check the client isn't starved of threads (raise the thread-pool minimum).", "Check for large values."])),

        Rule("redis.unreachable",
            p => p.HasErrorType("RedisConnectionException") || p.MessageContains("It was not possible to connect") || p.MessageContains("No connection is active") || p.MessageContains("No connection is available"),
            _ => new Explanation("redis.unreachable", "Can't reach Redis",
                "No connection could be made: wrong host or port, TLS on one side only, a firewall or private endpoint blocking you, or the server is down.",
                ["Check host and port (Azure: 6380 with TLS; Managed Redis: 10000).", "Check TLS matches the server.", "Check firewall rules / private endpoint and your VPN."],
                "redis-cli -h <host> -p <port> --tls PING")),

        Rule("redis.cluster",
            p => p.MessageContains("CLUSTERDOWN") || p.Message.Contains("MOVED", StringComparison.Ordinal) /* not "removed" */ || p.MessageContains("CROSSSLOT"),
            _ => new Explanation("redis.cluster", "Redis cluster problem",
                "The cluster is rebalancing or a shard is down (CLUSTERDOWN/MOVED), or a command touched keys in different slots (CROSSSLOT).",
                ["Wait for scaling or failover to finish.", "Use hash tags {…} so related keys share a slot."])),

        Rule("redis.oom",
            p => p.MessageContains("OOM command not allowed"),
            _ => new Explanation("redis.oom", "Redis is out of memory",
                "Redis reached maxmemory and its eviction policy doesn't allow freeing space (noeviction, or volatile-* with no keys that have TTLs), so writes fail.",
                ["Free memory or scale up.", "Give keys TTLs, or switch to an allkeys-* policy for a cache."])),
    ];
}
