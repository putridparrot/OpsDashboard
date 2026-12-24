using System.Globalization;
using System.Text.Json;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Snapshots;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Daily actual cost from Cost Management. Reader on the subscription is enough, unless billing hides charges from it.</summary>
public sealed class AzureCost(ArmHttp http, AzureScopeDiscovery discovery) : ICostProvider
{
    private const int MaxPages = 40;

    public string Provider => ProviderNames.Azure;

    public string SourceName => "Azure Cost Management";

    public async Task<ProviderResult<IReadOnlyList<CostLine>>> GetDailyAsync(IReadOnlyList<CloudScope> scopes, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        var result = await ReadAsync(reachable, from, to, cancellationToken);
        return result with { BlindSpots = [.. blindSpots, .. result.BlindSpots] };
    }

    /// <summary>One subscription at a time: Cost Management allows very few queries at once.</summary>
    internal async Task<ProviderResult<IReadOnlyList<CostLine>>> ReadAsync(IReadOnlyList<CloudScope> scopes, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var lines = new List<CostLine>();
        var blindSpots = new List<BlindSpot>();
        foreach (var subscription in ResourceGraph.SubscriptionIds(scopes))
        {
            try
            {
                string? url = AzureCostQuery.Url(subscription);
                for (var page = 0; url is not null && page < MaxPages; page++)
                {
                    var root = await http.PostReadAsync(url, AzureCostQuery.Body(from, to), cancellationToken, throttledRetries: 2);
                    lines.AddRange(AzureCostQuery.Lines(root, subscription).Where(l => AzureCostQuery.InScope(l, scopes)));
                    url = AzureCostQuery.NextLink(root);
                }
                if (url is not null)
                    blindSpots.Add(new BlindSpot(SourceName, $"some of subscription {subscription}'s cost", "There's more than this app reads."));
            }
            catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
            {
                var why = AzureDataKnowledge.Explain($"Reading cost for subscription {subscription}", $"Cost Management answered HTTP {ex.Message}",
                    $"az rest --method post --url {AzureCostQuery.Url(subscription)} --body \"{AzureCostQuery.Body(from, to).Replace("\"", "\\\"")}\"");
                blindSpots.Add(new BlindSpot(SourceName, $"cost of subscription {subscription}", why.Summary, why));
            }
        }
        return new ProviderResult<IReadOnlyList<CostLine>>(lines, blindSpots);
    }
}

/// <summary>Cost Management's query and its answer. Pure, so it's unit tested.</summary>
internal static class AzureCostQuery
{
    private const string Host = "https://management.azure.com/";

    public static string Url(string subscriptionId) =>
        $"{Host}subscriptions/{subscriptionId}/providers/Microsoft.CostManagement/query?api-version=2023-11-01";

    public static string Body(DateOnly from, DateOnly to) => JsonSerializer.Serialize(new
    {
        type = "ActualCost",
        timeframe = "Custom",
        timePeriod = new { from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
        dataset = new
        {
            granularity = "Daily",
            aggregation = new { totalCost = new { name = "Cost", function = "Sum" } },
            grouping = new[] { new { type = "Dimension", name = "ResourceGroupName" }, new { type = "Dimension", name = "ServiceName" } },
        },
    });

    public static IReadOnlyList<CostLine> Lines(JsonElement root, string subscriptionId)
    {
        var properties = root.GetProperty("properties");
        var columns = properties.GetProperty("columns").EnumerateArray().Select(c => AzureHealthGraph.Str(c, "name")).ToList();
        int Column(string name) => columns.FindIndex(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
        var (cost, date, group, service, currency) = (Column("Cost"), Column("UsageDate"), Column("ResourceGroupName"), Column("ServiceName"), Column("Currency"));
        if (cost < 0 || date < 0 || group < 0 || service < 0)
            throw new JsonException($"Cost Management returned unexpected columns: {string.Join(", ", columns)}.");
        return properties.GetProperty("rows").EnumerateArray()
            .Select(row => new CostLine(subscriptionId, Text(row[group]), Text(row[service]),
                DateOnly.ParseExact(row[date].ToString(), "yyyyMMdd", CultureInfo.InvariantCulture), row[cost].GetDecimal(), currency >= 0 ? Text(row[currency]) : ""))
            .ToList();

        static string Text(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    /// <summary>The next page, or null. The last page has an empty link; one to another host is never followed, as it would be sent your token.</summary>
    public static string? NextLink(JsonElement root) =>
        AzureHealthGraph.Str(root.GetProperty("properties"), "nextLink") is { Length: > 0 } link && link.StartsWith(Host, StringComparison.OrdinalIgnoreCase) ? link : null;

    /// <summary>Cost is read per subscription; an environment made of resource groups only counts theirs.</summary>
    public static bool InScope(CostLine line, IReadOnlyList<CloudScope> scopes) => scopes.Any(s =>
        string.Equals(AzureScopes.SubscriptionIdOf(s), line.ScopeId, StringComparison.OrdinalIgnoreCase)
        && (AzureScopes.ResourceGroupNameOf(s) is not { } group || group.Equals(line.Group, StringComparison.OrdinalIgnoreCase)));
}
