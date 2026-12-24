using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Signals;

/// <summary>
/// Implemented by plugins that can measure numbers worth watching over time, e.g. dead letters per subscription,
/// documents per search index or vCPU quota used. The core collects them on a schedule, keeps the history and
/// evaluates the user's signal rules against it. Read-only: collecting must never change anything.
/// </summary>
public interface ISignalSource
{
    string Name { get; }

    /// <summary>What this source measures, for choosing in rules.</summary>
    IReadOnlyList<SignalMetric> Metrics { get; }

    /// <summary>Current values, one per metric, subject and environment. Report what could be read; list the rest as blind spots.</summary>
    Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken);
}

/// <param name="Id">Stable id, prefixed with the area, e.g. <c>messaging.deadletter</c>.</param>
/// <param name="Unit">Shown after values, e.g. "messages", "%", "hours".</param>
public sealed record SignalMetric(string Id, string Title, string Unit = "")
{
    public string? Description { get; init; }

    /// <summary>Sample rules for this metric, offered as starting points on the Signals page.</summary>
    public IReadOnlyList<SignalSuggestion> Suggestions { get; init; } = [];
}

/// <summary>A sample rule: "flag when this metric does that". Nothing runs until the user saves it.</summary>
public sealed record SignalSuggestion(string Name, SignalCondition Condition, double Threshold = 0)
{
    public string? Description { get; init; }

    public double WindowHours { get; init; } = 1;

    /// <summary>Which subjects, with * as a wildcard; blank for all.</summary>
    public string? Subject { get; init; }

    public Severity Severity { get; init; } = Severity.Warning;
}

public enum SignalCondition
{
    Above,
    Below,

    /// <summary>Went up by more than the threshold over the window (0: any increase).</summary>
    IncreasedBy,

    /// <summary>Went up by more than the threshold percent over the window.</summary>
    IncreasedByPercent,

    /// <summary>Uses more than the threshold percent of its limit (quota, size).</summary>
    PercentOfLimitAbove,

    /// <summary>Hasn't changed for the whole window: something stopped flowing.</summary>
    Unchanged,

    /// <summary>Different from the previous check.</summary>
    Changed,

    /// <summary>Went down by more than the threshold percent over the window, e.g. an index losing documents.</summary>
    DecreasedByPercent,

    /// <summary>
    /// At the rate it rose over the window, reaches its limit within the threshold in days. Needs a limit and
    /// history covering at least a quarter of the window.
    /// </summary>
    ReachesLimitWithin,
}

/// <param name="Subject">What was measured, unique within the metric and environment, e.g. "sb-prod/orders/billing".</param>
public sealed record SignalSample(string Metric, string Subject, double Value)
{
    public string? EnvironmentName { get; init; }

    public string? Provider { get; init; }

    /// <summary>The most it can be (a quota or size limit), when there is one.</summary>
    public double? Limit { get; init; }

    /// <summary>The resource measured, so pages can link to the provider's portal.</summary>
    public string? ResourceId { get; init; }

    /// <summary>In-app link to look closer.</summary>
    public string? Href { get; init; }
}
