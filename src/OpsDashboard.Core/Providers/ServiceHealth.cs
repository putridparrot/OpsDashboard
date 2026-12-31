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

    /// <summary>How bad the provider says it is; null when it doesn't say.</summary>
    public Severity? Severity { get; init; }

    /// <summary>The event on the provider's own status page.</summary>
    public string? Link { get; init; }
}

/// <summary>A resource the provider reports as not fully available.</summary>
public sealed record ResourceHealthStatus(string Provider, string ResourceId, string State, string Source)
{
    public string Name => DisplayName ?? ResourceId[(ResourceId.LastIndexOf('/') + 1)..];

    /// <summary>For ids that don't end in a readable name.</summary>
    public string? DisplayName { get; init; }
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

    /// <summary>
    /// False when it reports public status that isn't tied to an account: it's then asked once, with no scopes, whichever
    /// environments there are, and what it reports belongs to none of them.
    /// </summary>
    bool NeedsScopes => true;

    /// <summary>Active events, plus any updated in the last <paramref name="history"/>.</summary>
    Task<ProviderResult<IReadOnlyList<HealthEvent>>> ListEventsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan history, CancellationToken cancellationToken);

    /// <summary>Resources that aren't fully available right now.</summary>
    Task<ProviderResult<IReadOnlyList<ResourceHealthStatus>>> ListUnhealthyResourcesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);

    IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes);

    /// <summary>
    /// Every event last read, for a provider that also reads events you don't follow; null when it has nothing beyond what
    /// <see cref="ListEventsAsync"/> gave. Never calls the provider.
    /// </summary>
    IReadOnlyList<Health.KnownEvent>? LastRead => null;
}
