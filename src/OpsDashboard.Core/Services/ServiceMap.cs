using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Services;

/// <summary>Traffic over one window: how many, how many failed, and how slow the slowest 5% were.</summary>
public sealed record TrafficStats(long Count, long Failures, double? P95Ms)
{
    public static TrafficStats None { get; } = new(0, 0, null);

    public double FailureRate => Count == 0 ? 0 : (double)Failures / Count;
}

public enum ServiceKind
{
    Service,
    Database,
    Storage,
    Messaging,
    Cache,
    External,
}

public enum ServiceHealth
{
    Healthy,
    Degraded,
    Failing,

    /// <summary>Had traffic in the previous window, none now.</summary>
    Silent,

    /// <summary>No traffic in either window.</summary>
    Idle,
}

/// <summary>A service (or a database, queue, external API…) on the map.</summary>
public sealed record ServiceNode(string Id, string Name, ServiceKind Kind, string Provider, TrafficStats Now, TrafficStats Before)
{
    /// <summary>Where it runs, when known: "App Service", "Function App", "Kubernetes"…</summary>
    public string? Host { get; init; }
    public int Instances { get; init; }
    public string? EnvironmentName { get; init; }

    /// <summary>The cloud resource it runs as, when known (e.g. the App Service's id), for a portal link.</summary>
    public string? ResourceId { get; init; }

    /// <summary>The telemetry sources it was seen in (e.g. Application Insights resource ids), for detail queries.</summary>
    public IReadOnlyList<string> Origins { get; init; } = [];
}

/// <summary>Calls from one node to another over the window.</summary>
public sealed record ServiceEdge(string From, string To, string Type, string Provider, TrafficStats Now, TrafficStats Before)
{
    public string Id => $"{From}→{To}|{Type}";

    /// <summary>Result codes of failed calls, e.g. "500", "Timeout".</summary>
    public IReadOnlyList<string> FailureCodes { get; init; } = [];

    /// <summary>An operation id with a failed call, to trace end to end.</summary>
    public string? SampleFailure { get; init; }

    /// <summary>The command that shows everything recorded for <see cref="SampleFailure"/>.</summary>
    public string? TraceCommand { get; init; }
    public IReadOnlyList<string> Origins { get; init; } = [];
}

/// <summary>A telemetry source that was read (e.g. an Application Insights resource), for diagnosing an empty or partial map.</summary>
public sealed record TelemetrySource(string Provider, string Id, string Name, long Requests, long Calls)
{
    public string? Problem { get; init; }
}

public sealed record ServiceMap(IReadOnlyList<ServiceNode> Nodes, IReadOnlyList<ServiceEdge> Edges, TimeSpan Window)
{
    public IReadOnlyList<TelemetrySource> Sources { get; init; } = [];

    /// <summary>Commands that show the same data, with the real resource ids.</summary>
    public IReadOnlyList<string> Commands { get; init; } = [];

    public static ServiceMap Empty(TimeSpan window) => new([], [], window);

    /// <summary>
    /// The map without services marked hidden in the catalogue (known noise, e.g. a developer's machine), and without
    /// the calls to and from them. Dependencies (databases, queues…) are never hidden.
    /// </summary>
    public ServiceMap WithoutHidden(IReadOnlySet<string> hiddenNames)
    {
        if (hiddenNames.Count == 0)
            return this;
        var hidden = Nodes.Where(n => n.Kind == ServiceKind.Service && hiddenNames.Contains(n.Name))
            .Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hidden.Count == 0)
            return this;
        return this with
        {
            Nodes = Nodes.Where(n => !hidden.Contains(n.Id)).ToList(),
            Edges = Edges.Where(e => !hidden.Contains(e.From) && !hidden.Contains(e.To)).ToList(),
        };
    }
}

public sealed record OperationStats(string Name, TrafficStats Stats)
{
    public IReadOnlyList<string> FailureCodes { get; init; } = [];
    public string? SampleFailure { get; init; }
    public string? TraceCommand { get; init; }
}

public sealed record ExceptionStats(string Type, string Message, long Count, string? SampleOperation)
{
    public string? TraceCommand { get; init; }
}

/// <summary>What a service is doing: its busiest or most-failing operations and its exceptions.</summary>
public sealed record ServiceDetails(IReadOnlyList<OperationStats> Operations, IReadOnlyList<ExceptionStats> Exceptions, IReadOnlyList<string> Commands);

/// <summary>
/// Builds the service map from a cloud's application telemetry: Application Insights on Azure, X-Ray on AWS,
/// Cloud Trace on GCP.
/// </summary>
public interface IServiceMapProvider
{
    string Provider { get; }

    string SourceName { get; }

    /// <summary>The map for <paramref name="window"/> up to now, with each item's stats for the window before too.</summary>
    Task<ProviderResult<ServiceMap>> GetMapAsync(IReadOnlyList<CloudScope> scopes, TimeSpan window, CancellationToken cancellationToken);

    Task<ServiceDetails> GetDetailsAsync(ServiceNode node, TimeSpan window, CancellationToken cancellationToken);
}
