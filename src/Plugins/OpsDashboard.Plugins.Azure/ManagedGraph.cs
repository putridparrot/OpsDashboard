using System.Globalization;
using System.Text.Json;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Services;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Azure Cache for Redis and Azure SignalR Service from Resource Graph, and their metrics. Pure, so it's unit tested.</summary>
internal static class ManagedGraph
{
    public const string RedisSource = "Azure Cache for Redis";
    public const string SignalRSource = "Azure SignalR Service";
    public const string RedisType = "microsoft.cache/redis";
    public const string ManagedRedisType = "microsoft.cache/redisenterprise";
    public const string SignalRType = "microsoft.signalrservice/signalr";

    public static string RedisQuery(IReadOnlyList<CloudScope> scopes) => $"""
        Resources
        | where type in~ ('{RedisType}', '{ManagedRedisType}')
        | where {ResourceGraph.ScopeFilter(scopes)}
        | extend p = properties
        | project id, name, type, location, resourceGroup, sku, zones,
            version = tostring(p.redisVersion), host = tostring(p.hostName), port = toint(p.port), sslPort = toint(p.sslPort),
            nonSsl = tobool(p.enableNonSslPort), minTls = tostring(p.minimumTlsVersion), publicNetwork = tostring(p.publicNetworkAccess),
            privateEndpoints = array_length(p.privateEndpointConnections), shardCount = toint(p.shardCount),
            replicas = toint(p.replicasPerMaster), config = p.redisConfiguration, state = tostring(p.provisioningState)
        | order by name asc
        """.Replace("\r", "");

    public static string SignalRQuery(IReadOnlyList<CloudScope> scopes) => $"""
        Resources
        | where type =~ '{SignalRType}'
        | where {ResourceGraph.ScopeFilter(scopes)}
        | extend p = properties
        | project id, name, location, resourceGroup, sku, host = tostring(p.hostName), features = p.features,
            publicNetwork = tostring(p.publicNetworkAccess), privateEndpoints = array_length(p.privateEndpointConnections),
            upstreams = array_length(p.upstream.templates), disableLocalAuth = tobool(p.disableLocalAuth), state = tostring(p.provisioningState)
        | order by name asc
        """.Replace("\r", "");

    public static IReadOnlyList<CacheInstance> ParseRedis(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var caches = new List<CacheInstance>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var managed = string.Equals(Str(row, "type"), ManagedRedisType, StringComparison.OrdinalIgnoreCase);
            var (skuName, family, capacity) = Sku(row);
            var config = row.TryGetProperty("config", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
            var persistence = new[] { ("rdb-backup-enabled", "RDB snapshots"), ("aof-backup-enabled", "AOF log") }
                .Where(x => Str(config, x.Item1) is "true").Select(x => x.Item2).ToList();

            caches.Add(new CacheInstance(ProviderNames.Azure, Str(row, "id") ?? "", Str(row, "name") ?? "", managed ? "Azure Managed Redis" : RedisSource)
            {
                Host = Str(row, "host"),
                Port = Int(row, "port"),
                TlsPort = Int(row, "sslPort") ?? (managed ? 10000 : null),
                NonTlsPortEnabled = Bool(row, "nonSsl"),
                MinimumTls = Str(row, "minTls"),
                Version = Str(row, "version"),
                Sku = skuName is null ? null : $"{skuName}{(family is null ? "" : $" {family}{capacity}")}",
                Shards = Int(row, "shardCount"), // "shards" is a reserved word in KQL
                Replicas = managed ? null : skuName is "Basic" ? 0 : Int(row, "replicas") ?? 1,
                PublicNetworkAccess = Str(row, "publicNetwork"),
                PrivateEndpoints = Int(row, "privateEndpoints") ?? 0,
                EvictionPolicy = Str(config, "maxmemory-policy") ?? (managed ? null : "volatile-lru"),
                Persistence = persistence.Count == 0 ? (managed ? null : "none") : string.Join(", ", persistence),
                IdentityAuth = Str(config, "aad-enabled") is { } aad ? aad == "true" : null,
                Location = Str(row, "location"),
                State = Str(row, "state"),
                MaxClients = MaxClients(skuName, family, capacity),
            });
        }
        return caches;
    }

    public static IReadOnlyList<RealtimeService> ParseSignalR(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        return doc.RootElement.EnumerateArray().Select(row =>
        {
            var (skuName, _, capacity) = Sku(row);
            var tier = row.TryGetProperty("sku", out var sku) ? Str(sku, "tier") : null;
            var mode = row.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array
                ? features.EnumerateArray().Where(f => Str(f, "flag") == "ServiceMode").Select(f => Str(f, "value")).FirstOrDefault()
                : null;
            var units = capacity ?? 1;
            return new RealtimeService(ProviderNames.Azure, Str(row, "id") ?? "", Str(row, "name") ?? "", SignalRSource)
            {
                Host = Str(row, "host"),
                Sku = skuName,
                Tier = tier,
                Units = units,
                ServiceMode = mode ?? "Default",
                PublicNetworkAccess = Str(row, "publicNetwork"),
                PrivateEndpoints = Int(row, "privateEndpoints") ?? 0,
                LocalAuthDisabled = Bool(row, "disableLocalAuth"),
                Upstreams = Int(row, "upstreams") ?? 0,
                Location = Str(row, "location"),
                State = Str(row, "state"),
                ConnectionQuota = tier is "Free" ? 20 : units * 1000,
            };
        }).ToList();
    }

    /// <summary>Connected-client limits of Azure Cache for Redis tiers (Basic/Standard C0–C6, Premium P1–P5).</summary>
    public static int? MaxClients(string? sku, string? family, int? capacity) => (sku, family, capacity) switch
    {
        ("Basic" or "Standard", "C", 0) => 256,
        ("Basic" or "Standard", "C", 1) => 1000,
        ("Basic" or "Standard", "C", 2) => 2000,
        ("Basic" or "Standard", "C", 3) => 5000,
        ("Basic" or "Standard", "C", 4) => 10000,
        ("Basic" or "Standard", "C", 5) => 15000,
        ("Basic" or "Standard", "C", 6) => 20000,
        ("Premium", "P", 1) => 7500,
        ("Premium", "P", 2) => 15000,
        ("Premium", "P", 3) => 30000,
        ("Premium", "P", 4 or 5) => 40000,
        _ => null,
    };

    // ---- Metrics ----------------------------------------------------------------------------------------------------

    public enum Aggregate { Max, Sum, Average }

    /// <param name="Name">The Azure Monitor metric name.</param>
    /// <param name="Key">The cloud-neutral name (CacheMetrics / RealtimeMetrics).</param>
    public sealed record MetricSpec(string Name, string Key, Aggregate Aggregate, double Scale = 1);

    public static readonly MetricSpec[] RedisMetrics =
    [
        new("usedmemorypercentage", Core.Managed.CacheMetrics.UsedMemoryPercent, Aggregate.Max),
        new("serverLoad", Core.Managed.CacheMetrics.ServerLoad, Aggregate.Max),
        new("connectedclients", Core.Managed.CacheMetrics.ConnectedClients, Aggregate.Max),
        new("evictedkeys", Core.Managed.CacheMetrics.Evictions, Aggregate.Sum),
        new("cachehits", Core.Managed.CacheMetrics.Hits, Aggregate.Sum),
        new("cachemisses", Core.Managed.CacheMetrics.Misses, Aggregate.Sum),
        new("operationsPerSecond", Core.Managed.CacheMetrics.OpsPerSecond, Aggregate.Max),
        new("errors", Core.Managed.CacheMetrics.Errors, Aggregate.Sum),
        new("cacheLatency", Core.Managed.CacheMetrics.LatencyMs, Aggregate.Average, 0.001),
    ];

    public static readonly MetricSpec[] SignalRMetrics =
    [
        new("ConnectionCount", Core.Managed.RealtimeMetrics.Connections, Aggregate.Max),
        new("ConnectionQuotaUtilization", Core.Managed.RealtimeMetrics.QuotaPercent, Aggregate.Max),
        new("ServerLoad", Core.Managed.RealtimeMetrics.ServerLoad, Aggregate.Max),
        new("MessageCount", Core.Managed.RealtimeMetrics.Messages, Aggregate.Sum),
        new("ServerConnectionCount", Core.Managed.RealtimeMetrics.ServerConnections, Aggregate.Max),
        new("ConnectionCloseCount", Core.Managed.RealtimeMetrics.Closes, Aggregate.Sum),
    ];

    /// <summary>Granularity fine enough to split the window from the one before it.</summary>
    public static TimeSpan Granularity(TimeSpan window) => window.TotalMinutes switch
    {
        <= 15 => TimeSpan.FromMinutes(1),
        <= 60 => TimeSpan.FromMinutes(5),
        <= 360 => TimeSpan.FromMinutes(30),
        _ => TimeSpan.FromHours(1),
    };

    /// <summary>Aggregates points into the current window and the one before it.</summary>
    public static MetricWindow Window(IEnumerable<(DateTimeOffset At, double? Value)> points, DateTimeOffset now, TimeSpan window, Aggregate aggregate, double scale = 1)
    {
        var list = points.Where(p => p.Value is not null).ToList();
        double? Of(DateTimeOffset from, DateTimeOffset to)
        {
            var values = list.Where(p => p.At >= from && p.At < to).Select(p => p.Value!.Value * scale).ToList();
            return values.Count == 0 ? null : aggregate switch
            {
                Aggregate.Max => values.Max(),
                Aggregate.Sum => values.Sum(),
                _ => values.Average(),
            };
        }
        return new MetricWindow(Of(now - window, now.AddSeconds(1)), Of(now - window - window, now - window));
    }

    /// <summary>
    /// What stopped the metrics being read, from each one's error (null: read). A bad request (400) only means this tier
    /// doesn't offer that metric, so it counts only when it happened to all of them.
    /// </summary>
    public static Exception? Failure(IReadOnlyList<Exception?> errors) =>
        errors.FirstOrDefault(e => e is not null and not global::Azure.RequestFailedException { Status: 400 })
        ?? (errors.All(e => e is not null) ? errors.FirstOrDefault() : null);

    // ---- Negotiate telemetry -------------------------------------------------------------------------------------------

    public static string NegotiateQuery(TimeSpan window) => $$"""
        let w = {{Math.Max(1, (int)window.TotalMinutes)}}m;
        requests
        | where timestamp > ago(2 * w) and name has 'negotiate'
        | extend window = iff(timestamp > ago(w), 'now', 'before'), hub = extract(@"([^/ ]+)/negotiate", 1, name)
        | summarize requests = count(), failures = countif(success == false), p95 = percentile(duration, 95),
            codes = make_set_if(resultCode, success == false, 5) by role = cloud_RoleName, hub, window
        """.Replace("\r", "");

    public static IReadOnlyList<NegotiateStats> ParseNegotiate(string source, Rows rows) =>
        rows.Where(r => r.GetValueOrDefault("hub") is { Length: > 0 })
            .GroupBy(r => (Role: r.GetValueOrDefault("role") ?? "", Hub: r["hub"]!))
            .Select(g =>
            {
                TrafficStats Of(string window) => g.FirstOrDefault(r => r.GetValueOrDefault("window") == window) is { } r
                    ? new TrafficStats((long)Num(r, "requests"), (long)Num(r, "failures"), double.TryParse(r.GetValueOrDefault("p95"), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null)
                    : TrafficStats.None;
                return new NegotiateStats(g.Key.Role, g.Key.Hub, Of("now"), Of("before"))
                {
                    FailureCodes = g.SelectMany(r => AppInsightsMap.List(r.GetValueOrDefault("codes"))).Distinct().ToList(),
                    Source = source,
                };
            })
            .ToList();

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private static (string? Name, string? Family, int? Capacity) Sku(JsonElement row) =>
        row.TryGetProperty("sku", out var sku) && sku.ValueKind == JsonValueKind.Object
            ? (Str(sku, "name"), Str(sku, "family"), Int(sku, "capacity"))
            : (null, null, null);

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.True => "true", JsonValueKind.False => "false", JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;

    private static int? Int(JsonElement e, string name) => int.TryParse(Str(e, name), out var i) ? i : null;

    private static bool? Bool(JsonElement e, string name) => Str(e, name) switch { "true" or "1" => true, "false" or "0" => false, _ => null }; // tobool() columns come as 1/0

    private static double Num(IReadOnlyDictionary<string, string?> row, string column) =>
        double.TryParse(row.GetValueOrDefault(column), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
}
