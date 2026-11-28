using System.Globalization;
using System.Text.Json;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Azure's own change log (Resource Graph <c>resourcechanges</c>, kept 14 days): who created, changed or deleted which
/// resource, and when. For "what changed before this started?".
/// </summary>
public sealed class AzureResourceChanges(ResourceGraphClient graph, AzureScopeDiscovery discovery) : IChangeFeed
{
    public string Name => "Azure resource changes";

    public async Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var scopes = environment.ScopesFor(ProviderNames.Azure);
        if (ResourceGraph.SubscriptionIds(scopes).Count == 0 || DateTimeOffset.UtcNow - to > ResourceChangesGraph.Kept)
            return new ProviderResult<IReadOnlyList<ChangeEvent>>([], []);

        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, Name, cancellationToken);
        var subscriptions = ResourceGraph.SubscriptionIds(reachable);
        if (subscriptions.Count == 0)
            return new ProviderResult<IReadOnlyList<ChangeEvent>>([], blindSpots);

        var (pages, _, truncated) = await graph.QueryAsync(ResourceChangesGraph.Query(reachable, from, to), subscriptions, ResourceChangesGraph.MaxChanges, cancellationToken);
        if (truncated)
            blindSpots = [.. blindSpots, new BlindSpot(Name, $"{environment.Name} older changes", $"More than {ResourceChangesGraph.MaxChanges:N0} changes in this range: only the latest are shown. Narrow the range.")];
        return new ProviderResult<IReadOnlyList<ChangeEvent>>(pages.SelectMany(p => ResourceChangesGraph.Parse(p, Name)).ToList(), blindSpots);
    }
}

/// <summary>The resource changes query and reading its rows. Pure, so unit tested.</summary>
internal static class ResourceChangesGraph
{
    /// <summary>Resource Graph keeps resource changes this long.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(14);

    public const int MaxChanges = 1000;

    public static string Query(IReadOnlyList<CloudScope> scopes, DateTimeOffset from, DateTimeOffset to) =>
        $"""
        resourcechanges
        | extend changeTime = todatetime(properties.changeAttributes.timestamp), target = tostring(properties.targetResourceId)
        | where changeTime between (datetime({Utc(from)}) .. datetime({Utc(to)}))
        | extend rg = tostring(split(target, '/')[4])
        | where {Filter(scopes)}
        | project changeTime, target, targetType = tolower(tostring(properties.targetResourceType)), changeType = tostring(properties.changeType),
            changedBy = tostring(properties.changeAttributes.changedBy), clientType = tostring(properties.changeAttributes.clientType),
            operation = tostring(properties.changeAttributes.operation), changed = bag_keys(properties.changes)
        | order by changeTime desc
        """.Replace("\r", "");

    /// <summary>Whole subscriptions, or just their resource groups' resources.</summary>
    internal static string Filter(IReadOnlyList<CloudScope> scopes)
    {
        var filters = scopes
            .Select(s => s.Kind switch
            {
                ScopeKinds.Subscription => $"subscriptionId =~ {ResourceGraph.Literal(s.Id)}",
                ScopeKinds.ResourceGroup when AzureScopes.SubscriptionIdOf(s) is { } sub && AzureScopes.ResourceGroupNameOf(s) is { } rg =>
                    $"(subscriptionId =~ {ResourceGraph.Literal(sub)} and rg =~ {ResourceGraph.Literal(rg)})",
                _ => null,
            })
            .OfType<string>()
            .Distinct()
            .ToList();
        return filters.Count == 0 ? "false" : string.Join(" or ", filters);
    }

    public static IReadOnlyList<ChangeEvent> Parse(string json, string source)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var events = new List<ChangeEvent>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var target = Str(row, "target");
            if (target.Length == 0 || !DateTimeOffset.TryParse(Str(row, "changeTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                continue;

            var name = target[(target.LastIndexOf('/') + 1)..];
            var changed = row.TryGetProperty("changed", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.EnumerateArray().Select(v => v.GetString()).OfType<string>().ToList()
                : [];
            var by = Str(row, "changedBy");
            var client = Str(row, "clientType");
            events.Add(new ChangeEvent(at, ChangeKind.Change, $"{Verb(Str(row, "changeType"))} {name}", source)
            {
                Detail = Detail(Str(row, "targetType"), changed, client),
                Actor = by.Length > 0 && !by.Equals("Unspecified", StringComparison.OrdinalIgnoreCase) ? by : null,
                Link = $"https://portal.azure.com/#@/resource{target}/changeAnalysis",
                ResourceId = target,
            });
        }
        return events;
    }

    private static string Verb(string changeType) => changeType switch
    {
        "Create" => "Created",
        "Delete" => "Deleted",
        _ => "Changed",
    };

    /// <summary>"microsoft.web/sites: properties.siteConfig.appSettings, tags (Azure Portal)".</summary>
    private static string Detail(string type, IReadOnlyList<string> changed, string client)
    {
        var what = changed.Count == 0 ? "" : $": {string.Join(", ", changed.Take(4))}{(changed.Count > 4 ? $" and {changed.Count - 4} more" : "")}";
        var via = client.Length > 0 && !client.Equals("Unspecified", StringComparison.OrdinalIgnoreCase) ? $" ({client})" : "";
        return $"{type}{what}{via}".Trim();
    }

    private static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
