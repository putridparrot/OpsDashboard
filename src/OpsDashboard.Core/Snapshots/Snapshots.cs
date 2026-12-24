using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Snapshots;

/// <summary>One environment's resources and daily cost at a point in time, kept on this machine.</summary>
public sealed record Snapshot
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid EnvironmentId { get; init; }
    public required string EnvironmentName { get; init; }
    public required DateTimeOffset TakenAt { get; init; }

    /// <summary>The environment's scopes when it was taken: a different set isn't comparable resource by resource.</summary>
    public IReadOnlyList<string> Scopes { get; init; } = [];

    public IReadOnlyList<SnapshotResource> Resources { get; init; } = [];

    /// <summary>Every resource in the scopes was read. When false, a missing resource may only be unread.</summary>
    public bool Complete { get; init; } = true;

    /// <summary>Resources that couldn't be read.</summary>
    public IReadOnlyList<BlindSpot> BlindSpots { get; init; } = [];

    public IReadOnlyList<CostLine> Costs { get; init; } = [];

    /// <summary>Cost that couldn't be read. Apart from the resources': it says nothing about those.</summary>
    public IReadOnlyList<BlindSpot> CostBlindSpots { get; init; } = [];
}

public sealed record SnapshotResource(string Id, string Name, string Type)
{
    public string Provider { get; init; } = "";
    public string? Kind { get; init; }
    public string? Group { get; init; }
    public string? ScopeId { get; init; }
    public string? Location { get; init; }
    public string? Sku { get; init; }
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    /// <summary>Configuration as path → value, without what changes by itself and with secrets hidden.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();

    /// <summary>The type without its provider namespace, e.g. "virtualmachines".</summary>
    public string ShortType => Type[(Type.IndexOf('/') + 1)..];

    public static SnapshotResource From(CloudResource r) => new(r.Id, r.Name, r.Type.ToLowerInvariant())
    {
        Provider = r.Provider, Kind = r.Kind, Group = r.Group, ScopeId = r.ScopeId, Location = r.Location, Sku = r.Sku, Tags = r.Tags, Properties = r.Properties,
    };
}

/// <summary>What one service cost in one resource group (or the provider's equivalent) on one day (UTC).</summary>
/// <param name="ScopeId">The subscription, account or project that is billed.</param>
public sealed record CostLine(string ScopeId, string Group, string Service, DateOnly Date, decimal Amount, string Currency);

public sealed record Money(decimal Amount, string Currency)
{
    public override string ToString() => string.IsNullOrEmpty(Currency) ? $"{Amount:N2}" : $"{Amount:N2} {Currency}";
}

/// <summary>What a list of snapshots shows, without loading each one.</summary>
public sealed record SnapshotSummary
{
    public required Guid Id { get; init; }
    public required Guid EnvironmentId { get; init; }
    public required string EnvironmentName { get; init; }
    public required DateTimeOffset TakenAt { get; init; }
    public int Resources { get; init; }
    public bool Complete { get; init; } = true;
    public IReadOnlyList<Money> MonthToDate { get; init; } = [];

    /// <summary>What differed from the snapshot before it; null for the first.</summary>
    public SnapshotChangeCounts? Changes { get; init; }
}

public sealed record SnapshotChangeCounts(DateTimeOffset Since, int Added, int Removed, int Modified, string Examples)
{
    public int Total => Added + Removed + Modified;

    public override string ToString() => string.Join(", ", new[]
    {
        Added > 0 ? $"{Added} added" : null, Removed > 0 ? $"{Removed} removed" : null, Modified > 0 ? $"{Modified} changed" : null,
    }.OfType<string>()) is { Length: > 0 } text ? text : "no changes";
}

/// <summary>Reads what a cloud charged, per day. Read-only.</summary>
public interface ICostProvider
{
    string Provider { get; }

    /// <summary>e.g. "Azure Cost Management".</summary>
    string SourceName { get; }

    /// <summary>Actual cost per day, resource group and service. A subscription that can't be read is a blind spot.</summary>
    Task<ProviderResult<IReadOnlyList<CostLine>>> GetDailyAsync(IReadOnlyList<CloudScope> scopes, DateOnly from, DateOnly to, CancellationToken cancellationToken);
}
