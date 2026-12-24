using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Queries;

/// <summary>A query language a provider can run, e.g. Azure Resource Graph or Log Analytics (both KQL).</summary>
/// <param name="NeedsTarget">Runs against a chosen target (e.g. a workspace) rather than the environment's scopes.</param>
public sealed record QueryKind(string Provider, string Kind, string DisplayName, bool NeedsTarget, bool UsesTimeRange, string Example);

/// <summary>Something a query runs against, e.g. a Log Analytics workspace or Application Insights resource.</summary>
public sealed record QueryTarget(string Provider, string Kind, string Id, string Name)
{
    public string? EnvironmentName { get; init; }
}

public sealed record QueryResult(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, bool Truncated, TimeSpan Duration)
{
    /// <summary>A one-cell result (e.g. <c>| count</c>) is shown as a single big number.</summary>
    public string? SingleValue => Columns.Count == 1 && Rows.Count == 1 ? Rows[0][0] : null;
}

/// <summary>Everything needed to run a query once.</summary>
public sealed record QueryRequest(string Provider, string Kind, string Text, IReadOnlyList<CloudScope> Scopes)
{
    public string? TargetId { get; init; }
    public int TimeRangeHours { get; init; } = 24;
    public int MaxRows { get; init; } = 1000;
}

/// <summary>Runs a provider's query languages. Read-only: queries can only read.</summary>
public interface IQueryRunner
{
    string Provider { get; }

    IReadOnlyList<QueryKind> Kinds { get; }

    Task<IReadOnlyList<QueryTarget>> ListTargetsAsync(string kind, IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);

    Task<QueryResult> RunAsync(QueryRequest request, CancellationToken cancellationToken);

    string DescribeCommand(QueryRequest request);
}

/// <summary>A query in the library. Stored with the settings (it holds no secrets), so it's exported with them.</summary>
public sealed class SavedQuery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";

    /// <summary>Groups the library, e.g. "Security" or "Exceptions".</summary>
    public string Category { get; set; } = "";

    /// <summary>What it finds and how to read the results.</summary>
    public string Description { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";

    /// <summary>Scope for scope-based languages (Resource Graph); null means every environment.</summary>
    public Guid? EnvironmentId { get; set; }

    /// <summary>Target for target-based languages (a workspace's resource id).</summary>
    public string? TargetId { get; set; }
    public string? TargetName { get; set; }

    public int TimeRangeHours { get; set; } = 24;

    /// <summary>Shown on the Overview and run in the background every <see cref="RefreshMinutes"/>.</summary>
    public bool Pinned { get; set; }
    public int RefreshMinutes { get; set; } = 15;

    /// <summary>Raise a finding (and colour the Overview card) when the query returns more rows than this.</summary>
    public int? AlertWhenRowsAbove { get; set; }
    public Severity AlertSeverity { get; set; } = Severity.Warning;
}

/// <summary>The latest outcome of running a saved query.</summary>
public sealed record QueryRun(Guid QueryId, DateTimeOffset At, QueryResult? Result, Explanation? Problem)
{
    public Severity? Alert { get; init; }
    public string? Command { get; init; }
}

/// <summary>Scheduling and alerting for pinned queries. Pure, so it's unit tested.</summary>
public static class QueryRules
{
    public static bool IsDue(SavedQuery query, QueryRun? last, DateTimeOffset now) =>
        query.Pinned && (last is null || now - last.At >= TimeSpan.FromMinutes(Math.Max(1, query.RefreshMinutes)));

    /// <summary>The severity to show when the query's alert condition holds, else null.</summary>
    public static Severity? Alert(SavedQuery query, QueryResult result)
    {
        if (query.AlertWhenRowsAbove is not { } limit)
            return null;
        // A one-cell numeric result (e.g. "| count") is compared by its value rather than its single row.
        var count = result.SingleValue is { } single && long.TryParse(single, out var n) ? n : result.Rows.Count;
        return count > limit ? query.AlertSeverity : null;
    }

    /// <summary>
    /// The environments a query is about, to know whose deployments to mark: the one it's set to, or those whose scopes hold
    /// the resource it runs against; otherwise all of them.
    /// </summary>
    public static IReadOnlyList<EnvironmentDefinition> EnvironmentsOf(SavedQuery query, IReadOnlyList<EnvironmentDefinition> all)
    {
        if (query.TargetId is { Length: > 0 } target)
        {
            // Scope ids are parts of the resource's id: a subscription, or a subscription and a resource group.
            var parts = target.Split('/', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var holding = all.Where(e => e.ScopesFor(query.Provider).Any(s => s.Id.Split('/', StringSplitOptions.RemoveEmptyEntries).All(parts.Contains))).ToList();
            return holding.Count > 0 ? holding : all;
        }
        return query.EnvironmentId is { } id && all.Where(e => e.Id == id).ToList() is { Count: > 0 } one ? one : all;
    }

    public static string Measure(QueryResult result) =>
        result.SingleValue is { } single && long.TryParse(single, out _) ? $"value {single}" : $"{result.Rows.Count} row(s)";
}
