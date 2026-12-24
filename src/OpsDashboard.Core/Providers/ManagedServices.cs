using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Providers;

/// <summary>A metric over the chosen window and the window before it (null when there was no data).</summary>
public sealed record MetricWindow(double? Now, double? Before);

/// <summary>Named metric windows, plus optional breakdowns (e.g. disconnects by category).</summary>
public sealed record ResourceMetrics(IReadOnlyDictionary<string, MetricWindow> Values)
{
    public static ResourceMetrics None { get; } = new(new Dictionary<string, MetricWindow>());

    /// <summary>Counts by category over the current window, e.g. connection closes by reason.</summary>
    public IReadOnlyDictionary<string, double> Breakdown { get; init; } = new Dictionary<string, double>();

    /// <summary>Why some or all of the values couldn't be read; null when they were (a value can still be null: no data).</summary>
    public Exception? Failure { get; init; }

    public MetricWindow Get(string name) => Values.GetValueOrDefault(name) ?? new MetricWindow(null, null);
}

/// <summary>A Redis (or Redis-compatible) cache: Azure Cache for Redis, Azure Managed Redis, ElastiCache, Memorystore…</summary>
public sealed record CacheInstance(string Provider, string Id, string Name, string Source)
{
    public string? Host { get; init; }
    public int? Port { get; init; }
    public int? TlsPort { get; init; }
    public bool? NonTlsPortEnabled { get; init; }
    public string? MinimumTls { get; init; }
    public string? Version { get; init; }

    /// <summary>The service tier, e.g. "Standard C1" or "Premium P2".</summary>
    public string? Sku { get; init; }
    public int? Shards { get; init; }
    public int? Replicas { get; init; }
    public string? PublicNetworkAccess { get; init; }
    public int PrivateEndpoints { get; init; }
    public string? EvictionPolicy { get; init; }
    public string? Persistence { get; init; }

    /// <summary>Sign-in with Entra ID (or the cloud's identity) is enabled, so no password is needed.</summary>
    public bool? IdentityAuth { get; init; }
    public string? Location { get; init; }
    public string? State { get; init; }

    /// <summary>The most clients this tier allows, when known.</summary>
    public int? MaxClients { get; init; }
    public string? EnvironmentName { get; init; }
}

/// <summary>A managed real-time messaging service, e.g. Azure SignalR Service.</summary>
public sealed record RealtimeService(string Provider, string Id, string Name, string Source)
{
    public string? Host { get; init; }
    public string? Sku { get; init; }
    public string? Tier { get; init; }
    public int? Units { get; init; }

    /// <summary>e.g. "Default", "Serverless", "Classic".</summary>
    public string? ServiceMode { get; init; }
    public string? PublicNetworkAccess { get; init; }
    public int PrivateEndpoints { get; init; }
    public bool? LocalAuthDisabled { get; init; }
    public int Upstreams { get; init; }
    public string? Location { get; init; }
    public string? State { get; init; }

    /// <summary>Concurrent connections the units allow, when known.</summary>
    public int? ConnectionQuota { get; init; }
    public string? EnvironmentName { get; init; }
}

/// <summary>Request stats for a real-time hub's negotiate endpoint, from application telemetry.</summary>
public sealed record NegotiateStats(string Service, string Hub, Services.TrafficStats Now, Services.TrafficStats Before)
{
    public IReadOnlyList<string> FailureCodes { get; init; } = [];
    public string? Source { get; init; }
}

public interface ICacheProvider
{
    string Provider { get; }

    string SourceName { get; }

    Task<ProviderResult<IReadOnlyList<CacheInstance>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);

    Task<ResourceMetrics> MetricsAsync(CacheInstance instance, TimeSpan window, CancellationToken cancellationToken);

    IReadOnlyList<string> Commands(CacheInstance instance);
}

public interface IRealtimeProvider
{
    string Provider { get; }

    string SourceName { get; }

    Task<ProviderResult<IReadOnlyList<RealtimeService>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);

    Task<ResourceMetrics> MetricsAsync(RealtimeService service, TimeSpan window, CancellationToken cancellationToken);

    /// <summary>Negotiate requests per hub from application telemetry (self-hosted or service-backed hubs).</summary>
    Task<ProviderResult<IReadOnlyList<NegotiateStats>>> NegotiateAsync(IReadOnlyList<CloudScope> scopes, TimeSpan window, CancellationToken cancellationToken);

    IReadOnlyList<string> Commands(RealtimeService service);
}

/// <summary>A short-lived token for a cloud data plane (e.g. Entra sign-in to Azure Redis), from the user's own login.</summary>
public sealed record DataPlaneToken(string User, string Token, DateTimeOffset ExpiresOn);

public interface IDataPlaneTokens
{
    string Provider { get; }

    /// <summary>A token for <paramref name="audience"/>, e.g. "https://redis.azure.com".</summary>
    Task<DataPlaneToken> GetAsync(string audience, CancellationToken cancellationToken);
}
