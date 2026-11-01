using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Service Health and Resource Health through Resource Graph (KQL). Pure, so it's unit tested.</summary>
internal static partial class ServiceHealthGraph
{
    public const string SourceName = "Azure Service Health";

    public static string SubscriptionFilter(IReadOnlyList<string> subscriptionIds) =>
        subscriptionIds.Count == 0 ? "false" : $"subscriptionId in~ ({string.Join(", ", subscriptionIds.Select(ResourceGraph.Literal))})";

    public static string EventsQuery(IReadOnlyList<string> subscriptionIds, TimeSpan history) =>
        $"""
        ServiceHealthResources
        | where type =~ 'Microsoft.ResourceHealth/events'
        | where {SubscriptionFilter(subscriptionIds)}
        | extend p = properties
        | where tostring(p.Status) =~ 'Active' or todatetime(p.LastUpdateTime) >= ago({(int)history.TotalDays}d)
        | project id, subscriptionId, trackingId = name, eventType = tostring(p.EventType), status = tostring(p.Status),
            title = tostring(p.Title), summary = tostring(p.Summary), impactStart = todatetime(p.ImpactStartTime),
            impactEnd = todatetime(p.ImpactMitigationTime), updated = todatetime(p.LastUpdateTime), impact = p.Impact
        | order by updated desc
        """.Replace("\r", "");

    public static string UnhealthyResourcesQuery(IReadOnlyList<string> subscriptionIds) =>
        $"""
        HealthResources
        | where type =~ 'microsoft.resourcehealth/availabilitystatuses'
        | where {SubscriptionFilter(subscriptionIds)}
        | extend p = properties
        | where tostring(p.availabilityState) !in~ ('Available', '')
        | project resourceId = tostring(p.targetResourceId), resourceType = tostring(p.targetResourceType),
            state = tostring(p.availabilityState), reason = tostring(p.reasonType), summary = tostring(p.summary),
            since = todatetime(p.occuredTime)
        """.Replace("\r", "");

    public static IReadOnlyList<HealthEvent> ParseEvents(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var events = new List<HealthEvent>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var (services, regions) = Impact(row);
            var trackingId = Str(row, "trackingId");
            events.Add(new HealthEvent(ProviderNames.Azure, trackingId ?? Str(row, "id") ?? "", Kind(Str(row, "eventType")),
                Str(row, "title") ?? "(untitled)", string.Equals(Str(row, "status"), "Active", StringComparison.OrdinalIgnoreCase), SourceName)
            {
                Summary = PlainText(Str(row, "summary") ?? ""),
                Start = Time(row, "impactStart"),
                End = Time(row, "impactEnd"),
                LastUpdated = Time(row, "updated"),
                Services = services,
                Regions = regions,
                Subscriptions = Str(row, "subscriptionId") is { } sub ? [sub] : [],
                TrackingId = trackingId,
            });
        }
        return events;
    }

    public static IReadOnlyList<ResourceHealthStatus> ParseResources(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        return doc.RootElement.EnumerateArray()
            .Where(row => Str(row, "resourceId") is { Length: > 0 })
            .Select(row => new ResourceHealthStatus(ProviderNames.Azure, Str(row, "resourceId")!, Str(row, "state") ?? "Unknown", SourceName)
            {
                ResourceType = Str(row, "resourceType"),
                Reason = Str(row, "reason"),
                Summary = PlainText(Str(row, "summary") ?? ""),
                Since = Time(row, "since"),
            })
            .ToList();
    }

    /// <summary>Keeps resources inside the scopes: a whole subscription, or only the resource groups chosen in it.</summary>
    public static bool InScopes(string resourceId, IReadOnlyList<CloudScope> scopes) =>
        scopes.Any(s => s.Kind switch
        {
            ScopeKinds.Subscription => resourceId.StartsWith($"/subscriptions/{s.Id}/", StringComparison.OrdinalIgnoreCase),
            ScopeKinds.ResourceGroup => resourceId.StartsWith(s.Id + "/", StringComparison.OrdinalIgnoreCase),
            _ => false,
        });

    public static HealthEventKind Kind(string? eventType) => eventType switch
    {
        "ServiceIssue" => HealthEventKind.ServiceIssue,
        "PlannedMaintenance" => HealthEventKind.PlannedMaintenance,
        "SecurityAdvisory" => HealthEventKind.SecurityAdvisory,
        _ => HealthEventKind.HealthAdvisory,
    };

    /// <summary>Service Health summaries are HTML; this keeps the text and paragraph breaks.</summary>
    public static string PlainText(string html)
    {
        var text = BlockTags().Replace(html, "\n");
        text = AnyTag().Replace(text, "");
        text = WebUtility.HtmlDecode(text);
        return BlankLines().Replace(text, "\n\n").Trim();
    }

    private static (IReadOnlyList<string> Services, IReadOnlyList<string> Regions) Impact(JsonElement row)
    {
        if (!row.TryGetProperty("impact", out var impact) || impact.ValueKind != JsonValueKind.Array)
            return ([], []);

        var services = new List<string>();
        var regions = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in impact.EnumerateArray())
        {
            if (Str(item, "ImpactedService") is { } service)
                services.Add(service);
            if (item.TryGetProperty("ImpactedRegions", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var region in list.EnumerateArray())
                {
                    if (Str(region, "ImpactedRegion") is { } name)
                        regions.Add(name);
                }
            }
        }
        return (services.Distinct().ToList(), regions.ToList());
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        Str(e, name) is { Length: > 0 } s && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    [GeneratedRegex(@"<\s*(br|/p|/li|/div|/h\d)\s*/?\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTags();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"\n\s*\n+")]
    private static partial Regex BlankLines();
}

/// <summary>Turns query results (rows of objects) into a table of display strings.</summary>
internal static class QueryTables
{
    public static (List<string> Columns, List<IReadOnlyList<string?>> Rows) FromObjectRows(IEnumerable<string> pages, int maxRows)
    {
        var columns = new List<string>();
        var rows = new List<Dictionary<string, string?>>();
        foreach (var page in pages)
        {
            using var doc = JsonDocument.Parse(page);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                if (rows.Count >= maxRows)
                    break;
                var values = new Dictionary<string, string?>();
                foreach (var cell in row.EnumerateObject())
                {
                    if (!columns.Contains(cell.Name))
                        columns.Add(cell.Name);
                    values[cell.Name] = Format(cell.Value);
                }
                rows.Add(values);
            }
        }
        return (columns, rows.Select(r => (IReadOnlyList<string?>)columns.Select(c => r.GetValueOrDefault(c)).ToList()).ToList());
    }

    public static string? Format(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String when value.TryGetDateTimeOffset(out var at) && value.GetString()!.Contains('T') => at.ToString("yyyy-MM-dd HH:mm:ss"),
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText(),
    };

    public static string? Format(object? value) => value switch
    {
        null => null,
        DateTimeOffset at => at.ToString("yyyy-MM-dd HH:mm:ss"),
        DateTime at => at.ToString("yyyy-MM-dd HH:mm:ss"),
        BinaryData data => data.ToString(),
        JsonElement json => Format(json),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
