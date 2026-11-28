using System.Diagnostics;
using Azure.Core;
using Azure.Monitor.Query;
using Azure.Monitor.Query.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Queries;

namespace OpsDashboard.Plugins.Azure;

/// <summary>KQL against Azure Resource Graph (your subscriptions) or a Log Analytics workspace / Application Insights resource.</summary>
public sealed class AzureQueries(ResourceGraphClient graph, TokenCredential credential, AzureScopeDiscovery discovery) : IQueryRunner
{
    public const string ResourceGraphKind = "resource-graph";
    public const string LogAnalyticsKind = "log-analytics";

    private readonly LogsQueryClient _logs = new(credential);

    public string Provider => ProviderNames.Azure;

    public IReadOnlyList<QueryKind> Kinds { get; } =
    [
        new(ProviderNames.Azure, ResourceGraphKind, "Azure Resource Graph (KQL)", NeedsTarget: false, UsesTimeRange: false,
            "Resources\n| summarize count() by type\n| order by count_ desc"),
        new(ProviderNames.Azure, LogAnalyticsKind, "Azure Log Analytics / Application Insights (KQL)", NeedsTarget: true, UsesTimeRange: true,
            "search *\n| summarize count() by $table\n| order by count_ desc"),
    ];

    /// <summary>The environment's chosen telemetry sources, then Log Analytics workspaces and Application Insights resources in the scopes.</summary>
    public async Task<IReadOnlyList<QueryTarget>> ListTargetsAsync(string kind, IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        if (kind != LogAnalyticsKind)
            return [];

        var chosen = AzureScopes.TelemetrySources(scopes)
            .Select(s => new QueryTarget(Provider, LogAnalyticsKind, s.Id, $"{s.Id[(s.Id.LastIndexOf('/') + 1)..]} (Application Insights)"))
            .ToList();
        var (reachable, _) = await AzureAccess.ReachableAsync(discovery, scopes, "Log Analytics", cancellationToken);
        if (reachable.Count == 0)
            return chosen;

        var kql = $"""
            Resources
            | where type in~ ('microsoft.operationalinsights/workspaces', 'microsoft.insights/components')
            | where {ResourceGraph.ScopeFilter(reachable)}
            | project id, name, type
            | order by name asc
            """;
        var (pages, _, _) = await graph.QueryAsync(kql, ResourceGraph.SubscriptionIds(reachable), 500, cancellationToken);
        var (_, rows) = QueryTables.FromObjectRows(pages, 500);
        static bool IsAppInsights(IReadOnlyList<string?> r) => r[2]?.Contains("components", StringComparison.OrdinalIgnoreCase) == true;
        // Chosen Application Insights are the environment's only ones, here as everywhere; workspaces still come from its scopes.
        return chosen.Concat(rows.Where(r => chosen.Count == 0 || !IsAppInsights(r)).Select(r => new QueryTarget(Provider, LogAnalyticsKind, r[0] ?? "",
                IsAppInsights(r) ? $"{r[1]} (Application Insights)" : $"{r[1]} (Log Analytics)")))
            .DistinctBy(t => t.Id.ToLowerInvariant())
            .ToList();
    }

    public async Task<QueryResult> RunAsync(QueryRequest request, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        if (request.Kind == ResourceGraphKind)
        {
            var (reachable, _) = await AzureAccess.ReachableAsync(discovery, request.Scopes, "Resource Graph", cancellationToken);
            var (pages, _, truncated) = await graph.QueryAsync(request.Text, ResourceGraph.SubscriptionIds(reachable), request.MaxRows, cancellationToken);
            var (columns, rows) = QueryTables.FromObjectRows(pages, request.MaxRows);
            return new QueryResult(columns, rows, truncated, watch.Elapsed);
        }

        if (string.IsNullOrEmpty(request.TargetId))
        {
            throw new ExplainedException(new Explanation("query.no-target", "Pick a workspace",
                "Log Analytics queries run against one workspace or Application Insights resource.", ["Choose one in the Target list."]));
        }

        var response = await _logs.QueryResourceAsync(new ResourceIdentifier(request.TargetId), request.Text,
            new QueryTimeRange(TimeSpan.FromHours(request.TimeRangeHours)), cancellationToken: cancellationToken);
        var result = response.Value;
        if (result.Status == LogsQueryResultStatus.Failure && result.Error is { } error)
            throw new InvalidOperationException($"{error.Code}: {error.Message}");

        var table = result.Table;
        var tableColumns = table.Columns.Select(c => c.Name).ToList();
        var tableRows = table.Rows.Take(request.MaxRows)
            .Select(row => (IReadOnlyList<string?>)Enumerable.Range(0, tableColumns.Count).Select(i => QueryTables.Format(row[i])).ToList())
            .ToList();
        return new QueryResult(tableColumns, tableRows, table.Rows.Count > request.MaxRows, watch.Elapsed);
    }

    public string DescribeCommand(QueryRequest request)
    {
        // One line with single spaces: easy to paste into any shell.
        var kql = System.Text.RegularExpressions.Regex.Replace(request.Text, @"\s+", " ").Trim().Replace("\"", "\\\"");
        var target = string.IsNullOrEmpty(request.TargetId) ? "<workspace-or-app-insights-resource-id>" : request.TargetId;
        if (request.Kind == ResourceGraphKind)
            return $"az graph query -q \"{kql}\" --subscriptions {string.Join(' ', ResourceGraph.SubscriptionIds(request.Scopes))} --first 1000";

        var hours = $"PT{request.TimeRangeHours}H";
        return request.TargetId?.Contains("/microsoft.insights/components/", StringComparison.OrdinalIgnoreCase) == true
            ? $"az monitor app-insights query --ids {target} --analytics-query \"{kql}\" --offset {request.TimeRangeHours}h"
            : $"az monitor log-analytics query -w $(az monitor log-analytics workspace show --ids {target} --query customerId -o tsv) --analytics-query \"{kql}\" --timespan {hours}";
    }
}
