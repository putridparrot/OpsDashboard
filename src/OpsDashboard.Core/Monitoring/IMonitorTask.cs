using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Monitoring;

/// <summary>
/// A background check. Each run reports the problems it currently sees; the scheduler de-duplicates them into
/// findings and clears those that stop being reported. Checks must only read from the systems they watch.
/// </summary>
public interface IMonitorTask
{
    string Id { get; }

    string Name { get; }

    string Description { get; }

    TimeSpan Interval { get; }

    Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken);
}

public sealed record MonitorContext(IReadOnlyList<EnvironmentDefinition> Environments, DateTimeOffset Now);

public sealed record MonitorResult(IReadOnlyList<FindingReport> Findings, IReadOnlyList<BlindSpot> BlindSpots)
{
    public static MonitorResult Empty { get; } = new([], []);
}

/// <summary>The latest run of a check, as shown on the Overview.</summary>
public sealed record CheckRun(
    string CheckId,
    string Name,
    DateTimeOffset StartedAt,
    TimeSpan Duration,
    bool Succeeded,
    int FindingCount,
    IReadOnlyList<BlindSpot> BlindSpots)
{
    public string? Error { get; init; }
    public Explanation? Explanation { get; init; }
}
