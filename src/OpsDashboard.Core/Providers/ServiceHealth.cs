using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Providers;

public enum HealthEventKind
{
    ServiceIssue,
    PlannedMaintenance,
    HealthAdvisory,
    SecurityAdvisory,
}

/// <summary>A provider status event affecting your subscriptions/accounts: an outage, planned maintenance or an advisory.</summary>
public sealed record HealthEvent(string Provider, string Id, HealthEventKind Kind, string Title, bool Active, string Source)
{
    public string Summary { get; init; } = "";
    public DateTimeOffset? Start { get; init; }
    public DateTimeOffset? End { get; init; }
    public DateTimeOffset? LastUpdated { get; init; }
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<string> Regions { get; init; } = [];
    public IReadOnlyList<string> Subscriptions { get; init; } = [];
    public string? TrackingId { get; init; }
    public string? EnvironmentName { get; init; }
}

/// <summary>A resource the provider reports as not fully available.</summary>
public sealed record ResourceHealthStatus(string Provider, string ResourceId, string State, string Source)
{
    public string Name => ResourceId[(ResourceId.LastIndexOf('/') + 1)..];
    public string? ResourceType { get; init; }
    public string? Summary { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset? Since { get; init; }
    public string? EnvironmentName { get; init; }
}

public interface IServiceHealthProvider
{
    string Provider { get; }

    string SourceName { get; }

    /// <summary>Active events, plus any updated in the last <paramref name="history"/>.</summary>
    Task<ProviderResult<IReadOnlyList<HealthEvent>>> ListEventsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan history, CancellationToken cancellationToken);

    /// <summary>Resources that aren't fully available right now.</summary>
    Task<ProviderResult<IReadOnlyList<ResourceHealthStatus>>> ListUnhealthyResourcesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);

    IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes);
}
