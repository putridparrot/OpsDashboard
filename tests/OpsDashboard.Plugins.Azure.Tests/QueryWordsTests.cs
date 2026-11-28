using System.Text.RegularExpressions;

namespace OpsDashboard.Plugins.Azure.Tests;

/// <summary>
/// A column named after a KQL keyword makes the whole query fail to parse ("shards" broke the Redis query, "last"
/// the services one), and only against the real service, so every query the app builds is checked here.
/// </summary>
public sealed partial class QueryWordsTests
{
    private const string Sub = "11111111-1111-1111-1111-111111111111";
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>KQL keywords that read like good column names.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "shards", "last", "first", "range", "set", "take", "top", "partition", "materialize", "between", "has", "contains", "in", "and", "or", "not",
    };

    public static TheoryData<string, string> Queries()
    {
        var scopes = new[] { AzureScopes.Subscription(Sub), AzureScopes.ResourceGroup(Sub, "rg") };
        return new TheoryData<string, string>
        {
            { "services", AppInsightsMap.ServicesQuery(Hour) },
            { "calls", AppInsightsMap.CallsQuery(Hour) },
            { "operations", AppInsightsMap.OperationsQuery("orders", Hour) },
            { "exceptions", AppInsightsMap.ExceptionsQuery("orders", Hour) },
            { "instances", AppInsightsMap.InstancesQuery("orders", Hour) },
            { "hosts", AppInsightsMap.HostsQuery("orders", Hour) },
            { "clues", AppInsightsMap.CluesQuery("orders", Hour) },
            { "alerts", AzureAlertRules.Query(scopes, TimeSpan.FromDays(7)) },
            { "resource changes", ResourceChangesGraph.Query(scopes, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow) },
            { "redis", ManagedGraph.RedisQuery(scopes) },
            { "signalr", ManagedGraph.SignalRQuery(scopes) },
            { "negotiate", ManagedGraph.NegotiateQuery(Hour) },
            { "clusters", ResourceGraph.BuildClusterQuery(scopes) },
            { "health events", ServiceHealthGraph.EventsQuery([Sub], TimeSpan.FromDays(30)) },
            { "unhealthy resources", ServiceHealthGraph.UnhealthyResourcesQuery([Sub]) },
            { "scope search", AzureScopeDiscovery.SearchQuery("dev") },
        };
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void No_column_is_named_after_a_kql_keyword(string name, string kql)
    {
        var columns = NewColumn().Matches(kql).Select(m => m.Groups[1].Value);

        Assert.True(columns.All(c => !Reserved.Contains(c)), $"The {name} query names a column after a KQL keyword: {string.Join(", ", columns.Where(Reserved.Contains))}");
    }

    // "name = expression" in project/extend/summarize, but not "==" comparisons.
    [GeneratedRegex(@"(?<![\w.=!<>])([A-Za-z_]\w*)\s*=(?!=|~)")]
    private static partial Regex NewColumn();
}
