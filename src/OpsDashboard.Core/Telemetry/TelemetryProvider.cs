using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Releases;

namespace OpsDashboard.Core.Telemetry;

/// <summary>Operations mentioning some text (an operation, user or session id, an email, a URL fragment or error text) in a time range.</summary>
public sealed record OperationSearch(string Text, DateTimeOffset From, DateTimeOffset To);

/// <summary>One of the slowest recent calls in a group, to drill into.</summary>
public sealed record SlowCall(DateTimeOffset Timestamp, string Name, double DurationMs, bool Success, string ResultCode, string OperationId, string Detail);

/// <summary>A service with a target in the catalogue: the names it reports under, its latency threshold and window.</summary>
public sealed record SloRequest(string Service, IReadOnlyList<string> Names, double? LatencyMs, int WindowDays);

/// <summary>Which services reported recently, and any serving requests on localhost.</summary>
public sealed record TelemetryInventory(IReadOnlyList<TelemetryRole> Roles, IReadOnlyList<LocalTraffic> Local);

/// <summary>
/// Application telemetry: requests, dependency calls, exceptions and traces, as Application Insights (or another APM)
/// records them. Each provider reads the telemetry resources it finds in the environment's scopes. Read-only.
/// </summary>
public interface ITelemetryProvider
{
    string Provider { get; }

    /// <summary>Shown next to results, e.g. "Application Insights".</summary>
    string SourceName { get; }

    /// <summary>Exceptions over the last 14 days grouped into issues (one per problem id).</summary>
    Task<ProviderResult<IReadOnlyList<IssueSummary>>> GetIssuesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);

    /// <summary>Operations that mention the search text, failures first.</summary>
    Task<ProviderResult<IReadOnlyList<OperationMatch>>> FindOperationsAsync(IReadOnlyList<CloudScope> scopes, OperationSearch search, CancellationToken cancellationToken);

    /// <summary>Every request, dependency, exception, trace and event in one operation, in time order.</summary>
    Task<ProviderResult<IReadOnlyList<CallRecord>>> GetCallsAsync(IReadOnlyList<CloudScope> scopes, string operationId, DateTimeOffset? around, CancellationToken cancellationToken);

    /// <summary>Usual duration and failure rate over the 7 days before, for the requests and dependencies in <paramref name="calls"/>.</summary>
    Task<ProviderResult<IReadOnlyList<CallBaseline>>> GetBaselinesAsync(IReadOnlyList<CloudScope> scopes, IReadOnlyList<CallRecord> calls, CancellationToken cancellationToken);

    /// <summary>How often the same failure happened in the 12 hours either side, and when it first appeared in the last 7 days.</summary>
    Task<ProviderResult<BlastRadius?>> GetBlastRadiusAsync(IReadOnlyList<CloudScope> scopes, CallRecord rootCause, CancellationToken cancellationToken);

    /// <summary>Requests and dependencies per group: the last 24 hours ("recent") and the 7 days before ("base").</summary>
    Task<ProviderResult<IReadOnlyList<PerfRow>>> GetPerformanceAsync(IReadOnlyList<CloudScope> scopes, long minimumCalls, CancellationToken cancellationToken);

    /// <summary>The slowest calls in a group in the last 24 hours.</summary>
    Task<ProviderResult<IReadOnlyList<SlowCall>>> GetSlowestAsync(IReadOnlyList<CloudScope> scopes, PerfGroup group, CancellationToken cancellationToken);

    /// <summary>Request counts per service over the burn-rate windows and each target window.</summary>
    Task<ProviderResult<IReadOnlyDictionary<string, SloWindows>>> GetSloWindowsAsync(IReadOnlyList<CloudScope> scopes, IReadOnlyList<SloRequest> services, CancellationToken cancellationToken);

    /// <summary>Services that reported in the last <paramref name="window"/>, and any serving requests on localhost.</summary>
    Task<ProviderResult<TelemetryInventory>> GetRecentServicesAsync(IReadOnlyList<CloudScope> scopes, TimeSpan window, CancellationToken cancellationToken);

    /// <summary>The versions each service reported requests from in the lookback, and when. Services without a version are included with an empty one.</summary>
    Task<ProviderResult<IReadOnlyList<VersionObservation>>> GetVersionsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan lookback, CancellationToken cancellationToken);

    /// <summary>Requests, exceptions and outgoing calls of the old version before a release and the new one after.</summary>
    Task<ProviderResult<ReleaseMeasurement>> GetReleaseMeasurementAsync(IReadOnlyList<CloudScope> scopes, ReleaseWindow window, CancellationToken cancellationToken);

    /// <summary>A query that charts a group's P50 and P95 over 8 days, to paste into the provider's own tools.</summary>
    string? TrendQuery(PerfGroup group) => null;
}

/// <summary>What one environment's slowdowns check found.</summary>
public sealed record PerformanceReport(IReadOnlyList<Slowdown> Slowdowns, IReadOnlyList<PerfGroup> Groups);
