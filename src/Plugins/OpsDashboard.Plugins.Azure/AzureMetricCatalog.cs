using System.Text.Json;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Signals;

namespace OpsDashboard.Plugins.Azure;

/// <summary>How a metric's 5-minute points over the last half hour become one value.</summary>
public enum MetricReduce
{
    /// <summary>The highest point: for percentages and loads, the peak matters.</summary>
    Max,

    /// <summary>All points added up: for counts such as throttled requests or 5xx responses.</summary>
    Sum,

    /// <summary>The lowest point: for availability, the dip matters.</summary>
    Min,
}

/// <summary>One Azure Monitor metric worth watching on one resource type, and how to turn it into a signal.</summary>
/// <param name="ResourceType">ARM type, lower case, e.g. microsoft.sql/servers/databases.</param>
/// <param name="Metric">Azure Monitor metric name, e.g. cpu_percent.</param>
/// <param name="Aggregation">Which aggregation to ask for: Maximum, Average, Total or Count.</param>
/// <param name="Limit">The value's ceiling (100 for percentages), so "% of limit" and forecasts work; null for counts.</param>
public sealed record MetricDefinition(string SignalId, string ResourceType, string Metric, string Aggregation, MetricReduce Reduce, string Title, string Unit, double? Limit)
{
    /// <summary>Azure Monitor dimension filter, e.g. <c>StatusCode eq '429'</c>.</summary>
    public string? Filter { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<SignalSuggestion> Suggestions { get; init; } = [];
}

/// <summary>The curated metrics: limits that cause outages when reached, readable with Reader.</summary>
public static class AzureMetricCatalog
{
    private static SignalSuggestion Busy(string what, double percent = 85) => new($"{what} over {percent}%", SignalCondition.PercentOfLimitAbove, percent)
    {
        Description = $"Peak {what.ToLowerInvariant()} over {percent}% in the last half hour.",
        Severity = Severity.Warning,
    };

    private static SignalSuggestion FullSoon(string what) => new($"{what} full within 2 weeks", SignalCondition.ReachesLimitWithin, 14)
    {
        Description = $"At the rate it grew over the last week, {what.ToLowerInvariant()} is full within 14 days.",
        WindowHours = 168,
        Severity = Severity.Error,
    };

    private static SignalSuggestion AnyAtAll(string what) => new($"{what}", SignalCondition.Above, 0)
    {
        Description = $"Any {what.ToLowerInvariant()} in the last half hour.",
    };

    /// <summary>The metrics to read, leaving out those of a part of the plugin that's off.</summary>
    public static IReadOnlyList<MetricDefinition> For(Func<string, bool> isPartOn) => All.Where(m => m.ResourceType switch
    {
        "microsoft.servicebus/namespaces" or "microsoft.eventhub/namespaces" => isPartOn(AzurePlugin.MessagingPart),
        "microsoft.cache/redis" => isPartOn(AzurePlugin.RedisPart),
        _ => true,
    }).ToList();

    public static readonly IReadOnlyList<MetricDefinition> All =
    [
        new("metric.sql.cpu", "microsoft.sql/servers/databases", "cpu_percent", "Maximum", MetricReduce.Max, "Azure SQL database CPU", "%", 100) { Suggestions = [Busy("SQL CPU")] },
        new("metric.sql.dtu", "microsoft.sql/servers/databases", "dtu_consumption_percent", "Maximum", MetricReduce.Max, "Azure SQL database DTU used", "%", 100)
        {
            Description = "DTU-based databases only.", Suggestions = [Busy("SQL DTU")],
        },
        new("metric.sql.storage", "microsoft.sql/servers/databases", "storage_percent", "Maximum", MetricReduce.Max, "Azure SQL database storage used", "%", 100)
        {
            Suggestions = [Busy("SQL storage", 80), FullSoon("SQL storage")],
        },
        new("metric.postgres.cpu", "microsoft.dbforpostgresql/flexibleservers", "cpu_percent", "Maximum", MetricReduce.Max, "PostgreSQL CPU", "%", 100) { Suggestions = [Busy("PostgreSQL CPU")] },
        new("metric.postgres.memory", "microsoft.dbforpostgresql/flexibleservers", "memory_percent", "Maximum", MetricReduce.Max, "PostgreSQL memory", "%", 100) { Suggestions = [Busy("PostgreSQL memory", 90)] },
        new("metric.postgres.storage", "microsoft.dbforpostgresql/flexibleservers", "storage_percent", "Maximum", MetricReduce.Max, "PostgreSQL storage used", "%", 100)
        {
            Suggestions = [Busy("PostgreSQL storage", 80), FullSoon("PostgreSQL storage")],
        },
        new("metric.mysql.cpu", "microsoft.dbformysql/flexibleservers", "cpu_percent", "Maximum", MetricReduce.Max, "MySQL CPU", "%", 100) { Suggestions = [Busy("MySQL CPU")] },
        new("metric.mysql.storage", "microsoft.dbformysql/flexibleservers", "storage_percent", "Maximum", MetricReduce.Max, "MySQL storage used", "%", 100)
        {
            Suggestions = [Busy("MySQL storage", 80), FullSoon("MySQL storage")],
        },
        new("metric.cosmos.ru", "microsoft.documentdb/databaseaccounts", "NormalizedRUConsumption", "Maximum", MetricReduce.Max, "Cosmos DB RU used (busiest partition)", "%", 100)
        {
            Description = "Peak share of provisioned throughput used by the busiest partition. At 100% requests get throttled (429).",
            Suggestions = [Busy("Cosmos DB RU", 90)],
        },
        new("metric.cosmos.throttled", "microsoft.documentdb/databaseaccounts", "TotalRequests", "Count", MetricReduce.Sum, "Cosmos DB throttled requests (429)", "requests", null)
        {
            Filter = "StatusCode eq '429'",
            Suggestions = [AnyAtAll("Cosmos DB throttling")],
        },
        new("metric.redis.memory", "microsoft.cache/redis", "usedmemorypercentage", "Maximum", MetricReduce.Max, "Redis memory used", "%", 100)
        {
            Description = "When full, Redis evicts keys or refuses writes, depending on its policy.", Suggestions = [Busy("Redis memory", 85)],
        },
        new("metric.redis.load", "microsoft.cache/redis", "serverLoad", "Maximum", MetricReduce.Max, "Redis server load", "%", 100) { Suggestions = [Busy("Redis server load", 80)] },
        new("metric.plan.cpu", "microsoft.web/serverfarms", "CpuPercentage", "Maximum", MetricReduce.Max, "App Service plan CPU", "%", 100) { Suggestions = [Busy("App Service plan CPU")] },
        new("metric.plan.memory", "microsoft.web/serverfarms", "MemoryPercentage", "Maximum", MetricReduce.Max, "App Service plan memory", "%", 100) { Suggestions = [Busy("App Service plan memory", 90)] },
        new("metric.site.5xx", "microsoft.web/sites", "Http5xx", "Total", MetricReduce.Sum, "App Service / Functions 5xx responses", "responses", null)
        {
            Suggestions = [new("5xx responses jumped", SignalCondition.IncreasedByPercent, 100) { Description = "Server errors doubled within an hour.", Severity = Severity.Warning }],
        },
        new("metric.eventhub.throttled", "microsoft.eventhub/namespaces", "ThrottledRequests", "Total", MetricReduce.Sum, "Event Hubs throttled requests", "requests", null)
        {
            Description = "The namespace hit its throughput units.", Suggestions = [AnyAtAll("Event Hubs throttling")],
        },
        new("metric.servicebus.throttled", "microsoft.servicebus/namespaces", "ThrottledRequests", "Total", MetricReduce.Sum, "Service Bus throttled requests", "requests", null)
        {
            Suggestions = [AnyAtAll("Service Bus throttling")],
        },
        new("metric.servicebus.errors", "microsoft.servicebus/namespaces", "ServerErrors", "Total", MetricReduce.Sum, "Service Bus server errors", "errors", null)
        {
            Suggestions = [AnyAtAll("Service Bus server errors")],
        },
        new("metric.storage.availability", "microsoft.storage/storageaccounts", "Availability", "Average", MetricReduce.Min, "Storage account availability", "%", null)
        {
            Suggestions = [new("Storage availability dipped", SignalCondition.Below, 99.9) { Description = "Requests failing on Azure's side (below 99.9% in a 5-minute window).", Severity = Severity.Warning }],
        },
        new("metric.keyvault.saturation", "microsoft.keyvault/vaults", "SaturationShoebox", "Maximum", MetricReduce.Max, "Key Vault capacity used", "%", 100)
        {
            Description = "Share of the vault's request limit used. At 100% Key Vault throttles, and apps fail to read secrets.",
            Suggestions = [Busy("Key Vault capacity", 75)],
        },
        new("metric.appgw.unhealthy", "microsoft.network/applicationgateways", "UnhealthyHostCount", "Maximum", MetricReduce.Max, "Application Gateway unhealthy backends", "hosts", null)
        {
            Suggestions = [AnyAtAll("Unhealthy backend hosts")],
        },
    ];

    public static IEnumerable<string> ResourceTypes => All.Select(m => m.ResourceType).Distinct();

    /// <summary>
    /// One number from an Azure Monitor metrics response (the items of its <c>value</c> list): the chosen aggregation of
    /// each point, reduced. Null when there are no data points (nothing happened, or the metric isn't emitted).
    /// </summary>
    public static double? Reduce(IEnumerable<JsonElement> metrics, MetricDefinition definition)
    {
        var field = definition.Aggregation.ToLowerInvariant();
        var points = metrics
            .SelectMany(m => Items(m, "timeseries"))
            .SelectMany(t => Items(t, "data"))
            .Where(d => d.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number)
            .Select(d => d.GetProperty(field).GetDouble())
            .ToList();
        if (points.Count == 0)
            return definition.Reduce == MetricReduce.Sum ? 0 : null; // no points for a count means none happened
        return Math.Round(definition.Reduce switch
        {
            MetricReduce.Sum => points.Sum(),
            MetricReduce.Min => points.Min(),
            _ => points.Max(),
        }, 2);
    }

    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    /// <summary>The last half hour of the metric in 5-minute points.</summary>
    public static string Url(string resourceId, MetricDefinition definition) =>
        $"https://management.azure.com{resourceId}/providers/microsoft.insights/metrics?api-version=2023-10-01" +
        $"&metricnames={Uri.EscapeDataString(definition.Metric)}&aggregation={definition.Aggregation}&timespan=PT30M&interval=PT5M" +
        (definition.Filter is { } filter ? $"&$filter={Uri.EscapeDataString(filter)}" : "");

    /// <summary>A readable subject: "server/database" for databases (the resource name alone repeats across servers).</summary>
    public static string Subject(string resourceId)
    {
        var parts = resourceId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return resourceId.Contains("/databases/", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2 ? $"{parts[^3]}/{parts[^1]}" : parts.LastOrDefault() ?? resourceId;
    }
}
