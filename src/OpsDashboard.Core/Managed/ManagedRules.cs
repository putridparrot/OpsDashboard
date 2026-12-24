using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Managed;

/// <summary>Metric names providers fill in, so rules and pages are cloud-neutral.</summary>
public static class CacheMetrics
{
    public const string UsedMemoryPercent = "usedMemoryPercent";
    public const string ServerLoad = "serverLoad";
    public const string ConnectedClients = "connectedClients";
    public const string Evictions = "evictions";
    public const string Hits = "hits";
    public const string Misses = "misses";
    public const string OpsPerSecond = "opsPerSecond";
    public const string Errors = "errors";
    public const string LatencyMs = "latencyMs";
}

public static class RealtimeMetrics
{
    public const string Connections = "connections";
    public const string QuotaPercent = "quotaPercent";
    public const string ServerLoad = "serverLoad";
    public const string Messages = "messages";
    public const string ServerConnections = "serverConnections";
    public const string Closes = "closes";
}

/// <param name="Key">Stable while the problem lasts, for de-duplicating findings.</param>
public sealed record ManagedProblem(string Key, Severity Severity, string Title, Explanation Why);

/// <summary>What's wrong with a Redis cache, from its configuration and metrics. Pure, so it's unit tested.</summary>
public static class CacheRules
{
    public static IReadOnlyList<ManagedProblem> Judge(CacheInstance cache, ResourceMetrics metrics)
    {
        var problems = new List<ManagedProblem>();
        void Add(string key, Severity severity, string title, string summary, string cause, params string[] check) =>
            problems.Add(new ManagedProblem(key, severity, title, new Explanation($"cache.{key}", summary, cause, check)));

        var memory = metrics.Get(CacheMetrics.UsedMemoryPercent).Now;
        var evictions = metrics.Get(CacheMetrics.Evictions);
        if (memory >= 90)
        {
            Add("memory-full", Severity.Error, $"{cache.Name} is {memory:0}% full", "Almost out of memory",
                $"Used memory is {memory:0}% of the maximum. {(cache.EvictionPolicy == "noeviction" ? "With the noeviction policy, writes will start failing with OOM errors." : "Keys are (or soon will be) evicted to make room, so the cache stops holding what apps expect.")}",
                "Find the biggest key prefixes (Key-space summary).", "Check keys have TTLs.", "Scale up, or add shards on clustered tiers.");
        }
        else if (memory >= 80)
        {
            Add("memory-high", Severity.Warning, $"{cache.Name} is {memory:0}% full", "Memory getting full",
                $"Used memory is {memory:0}% of the maximum.", "Check for keys without TTLs and for growing key prefixes.");
        }

        if (evictions.Now > 0 && (evictions.Before is null or 0 || evictions.Now >= evictions.Before * 2))
        {
            Add("evicting", Severity.Warning, $"{cache.Name} is evicting keys", "Evicting keys",
                $"{evictions.Now:N0} keys were evicted in this window{Was(evictions.Before, "N0")}: Redis is removing keys to stay within memory, so apps get more cache misses.",
                "Check memory use and the eviction policy.", "Look for a new or growing key prefix.");
        }

        var load = metrics.Get(CacheMetrics.ServerLoad).Now;
        if (load >= 80)
        {
            Add("server-load", load >= 90 ? Severity.Error : Severity.Warning, $"{cache.Name} server load is {load:0}%", "Redis is busy",
                $"Server load is {load:0}%. Redis runs commands on one thread, so above about 80% requests queue and clients see timeouts.",
                "Look for slow commands (SLOWLOG) and big values.", "Avoid KEYS and large range reads in apps.", "Scale up or out.");
        }

        if (cache.MaxClients is { } max && metrics.Get(CacheMetrics.ConnectedClients).Now is { } clients && clients >= max * 0.85)
        {
            Add("connections", Severity.Warning, $"{cache.Name} has {clients:N0} of {max:N0} connections", "Near the connection limit",
                $"{clients:N0} clients are connected and this tier allows {max:N0}. New connections will be refused near the limit.",
                "Check apps reuse one connection (a ConnectionMultiplexer per app, not per request).", "Look at the client list for unexpected callers.");
        }

        var hits = metrics.Get(CacheMetrics.Hits);
        var misses = metrics.Get(CacheMetrics.Misses);
        if (HitRatio(hits.Now, misses.Now) is { } now && HitRatio(hits.Before, misses.Before) is { } before
            && hits.Now + misses.Now >= 1000 && hits.Before + misses.Before >= 1000 // a quiet hour's ratio says little
            && now < 0.8 && before - now >= 0.1)
        {
            Add("hit-ratio", Severity.Warning, $"{cache.Name} hit ratio fell to {now:P0}", "Fewer cache hits",
                $"The hit ratio fell from {before:P0} to {now:P0}: more requests go to the database behind the cache.",
                "Check for evictions or a flush.", "Check a recent deployment didn't change key names or TTLs.");
        }

        var latency = metrics.Get(CacheMetrics.LatencyMs);
        if (latency.Now >= 5 && latency.Before is > 0 && latency.Now >= latency.Before * 2)
        {
            Add("latency", Severity.Warning, $"{cache.Name} is slower", "Higher latency",
                $"Average latency is {latency.Now:0.#} ms{Was(latency.Before, "0.#")}.",
                "Check server load and slow commands.", "Check network between apps and Redis (same region?).");
        }

        if (metrics.Get(CacheMetrics.Errors).Now > 0)
        {
            Add("errors", Severity.Warning, $"{cache.Name} reported errors", "Redis reported errors",
                "The cache reported errors in this window, e.g. a failover, a dropped connection or an import/export failure.",
                "Check the resource's activity log and Resource Health.");
        }

        if (cache.NonTlsPortEnabled == true)
        {
            Add("non-tls", Severity.Warning, $"{cache.Name} accepts unencrypted connections", "Non-TLS port open",
                $"Port {cache.Port ?? 6379} accepts plain-text connections, so the access key and data can be read on the network.",
                "Move clients to the TLS port, then disable the non-TLS port.");
        }

        if (cache.MinimumTls is "1.0" or "1.1")
        {
            Add("old-tls", Severity.Warning, $"{cache.Name} allows TLS {cache.MinimumTls}", "Old TLS allowed",
                $"The minimum TLS version is {cache.MinimumTls}, which is deprecated.", "Set the minimum TLS version to 1.2.");
        }

        if (Major(cache.Version) is < 6)
        {
            Add("old-version", Severity.Warning, $"{cache.Name} runs Redis {cache.Version}", "Old Redis version",
                $"Redis {cache.Version} is out of support.", "Upgrade to Redis 6 or later.");
        }

        if (cache.PublicNetworkAccess is "Enabled" && cache.PrivateEndpoints == 0)
        {
            Add("public", Severity.Info, $"{cache.Name} is reachable from the internet", "Public network access",
                "Public network access is on and there's no private endpoint, so only the access key (or sign-in) and any firewall rules protect it.",
                "Use a private endpoint, or at least firewall rules.");
        }

        if (cache.Replicas == 0)
        {
            Add("no-replica", Severity.Info, $"{cache.Name} has no replica", "No replica",
                "There's a single node: no failover, and data is lost if it restarts (no SLA on the Basic tier).",
                "Use a tier with a replica for anything that matters.");
        }

        return problems;
    }

    public static double? HitRatio(double? hits, double? misses) =>
        hits is null || misses is null || hits + misses <= 0 ? null : hits / (hits + misses);

    private static int? Major(string? version) =>
        version is not null && int.TryParse(version.Split('.')[0], out var major) ? major : null;

    internal static string Was(double? before, string format) => before is { } b ? $" (was {b.ToString(format)})" : "";
}

/// <summary>What's wrong with a real-time service (e.g. Azure SignalR), from configuration and metrics. Pure.</summary>
public static class RealtimeRules
{
    /// <summary>What each SignalR connection-close category means.</summary>
    public static readonly IReadOnlyDictionary<string, string> CloseReasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Normal"] = "closed normally by the client or server",
        ["Throttled"] = "rejected for going over the connection or message quota",
        ["PingTimeout"] = "the client stopped answering pings (network drop, sleeping device)",
        ["NoAvailableServer"] = "no app server was connected to take the client (Default mode)",
        ["InvokeUpstreamFailed"] = "the upstream (serverless) endpoint failed",
        ["SlowClient"] = "the client couldn't keep up with the messages sent to it",
        ["HubNotFound"] = "the client asked for a hub no app server has registered",
        ["ServiceTransientError"] = "a short-lived problem inside the service",
        ["BadRequest"] = "the client sent a malformed request",
        ["ClosedByAppServer"] = "the app server closed it",
        ["ServiceReload"] = "the service instance restarted (e.g. maintenance)",
        ["ServiceModeSwitched"] = "the service mode changed",
        ["Unauthorized"] = "the client's access token was rejected",
    };

    public static IReadOnlyList<ManagedProblem> Judge(RealtimeService service, ResourceMetrics metrics)
    {
        var problems = new List<ManagedProblem>();
        void Add(string key, Severity severity, string title, string summary, string cause, params string[] check) =>
            problems.Add(new ManagedProblem(key, severity, title, new Explanation($"realtime.{key}", summary, cause, check)));

        var quota = metrics.Get(RealtimeMetrics.QuotaPercent).Now
                    ?? (service.ConnectionQuota is > 0 && metrics.Get(RealtimeMetrics.Connections).Now is { } c ? c * 100 / service.ConnectionQuota : null);
        if (quota >= 80)
        {
            Add("quota", quota >= 90 ? Severity.Error : Severity.Warning, $"{service.Name} is at {quota:0}% of its connection quota", "Near the connection quota",
                $"Connections are at {quota:0}% of what {service.Units} unit(s) allow; over the quota new clients are refused (Throttled).",
                "Add units, or turn on autoscale.", "Check clients aren't reconnecting in a loop.");
        }

        var load = metrics.Get(RealtimeMetrics.ServerLoad).Now;
        if (load >= 80)
        {
            Add("server-load", load >= 90 ? Severity.Error : Severity.Warning, $"{service.Name} server load is {load:0}%", "Service is busy",
                $"Server load is {load:0}%: message delivery slows and connections may be dropped.", "Add units.", "Look for broadcast storms (very high message counts).");
        }

        var closes = metrics.Breakdown.Where(b => !b.Key.Equals("Normal", StringComparison.OrdinalIgnoreCase) && b.Value > 0).OrderByDescending(b => b.Value).ToList();
        var total = metrics.Breakdown.Values.Sum();
        var abnormal = closes.Sum(b => b.Value);
        if (abnormal >= 10 && total > 0 && abnormal / total >= 0.01)
        {
            var top = string.Join("; ", closes.Take(3).Select(b => $"{b.Value:N0} {b.Key} ({CloseReasons.GetValueOrDefault(b.Key, "other")})"));
            Add("abnormal-closes", Severity.Warning, $"{service.Name}: {abnormal:N0} connections closed abnormally", "Abnormal disconnects",
                $"{abnormal / total:P0} of closed connections ended badly: {top}.",
                "NoAvailableServer: check the app servers are running and connected.", "PingTimeout: check client networks / proxies.", "Throttled: check the quota.");
        }

        if (string.Equals(service.ServiceMode, "Default", StringComparison.OrdinalIgnoreCase)
            && metrics.Get(RealtimeMetrics.ServerConnections).Now is 0
            && metrics.Get(RealtimeMetrics.ServerConnections).Before is > 0)
        {
            Add("no-app-servers", Severity.Error, $"{service.Name} has no app servers connected", "No app servers",
                "In Default mode clients are passed to your app servers, and none are connected now (they were before): clients can't connect.",
                "Check the app (with the Azure SignalR SDK) is running.", "Check its connection string / identity still works.");
        }

        if (service.Tier is "Free")
        {
            Add("free-tier", Severity.Info, $"{service.Name} is on the Free tier", "Free tier",
                "The Free tier allows 20 connections and has no SLA.", "Use Standard or Premium for anything real.");
        }

        if (service.LocalAuthDisabled == false)
        {
            Add("local-auth", Severity.Info, $"{service.Name} allows access keys", "Access keys allowed",
                "Clients can use access keys as well as Entra ID; leaked keys give full access.", "Disable local auth once apps use managed identity.");
        }

        return problems;
    }
}
