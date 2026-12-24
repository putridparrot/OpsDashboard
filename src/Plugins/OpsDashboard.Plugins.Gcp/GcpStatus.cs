using System.Text.Json;
using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Plugins.Gcp;

/// <summary>Google Cloud's public status page: its incidents, products, and (from Google's published address ranges) its regions.</summary>
public sealed class GcpStatus : PublicStatusSource
{
    public const string Incidents = GcpStatusRules.Site + "/incidents.json";
    internal const string Products = GcpStatusRules.Site + "/products.json";

    /// <summary>The status page has no list of regions; this file names each one.</summary>
    internal const string Ranges = "https://www.gstatic.com/ipranges/cloud.json";

    public GcpStatus(ExplanationEngine explanations, SettingsService settings, TimeProvider time) : base(null, explanations, settings, time)
    {
    }

    internal GcpStatus(HttpClient http, ExplanationEngine explanations, SettingsService settings, TimeProvider time) : base(http, explanations, settings, time)
    {
    }

    public override string Provider => ProviderNames.Gcp;

    public override string DisplayName => "Google Cloud";

    public override string Site => GcpStatusRules.Site;

    public override IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes) => [$"curl {Incidents}"];

    protected override async Task<PublicStatus> ReadAsync(Gaps gaps, CancellationToken cancellationToken)
    {
        var products = OptionalAsync(Products, "list of products", gaps, cancellationToken, catalog: true);
        var ranges = OptionalAsync(Ranges, "list of regions", gaps, cancellationToken, catalog: true);
        var incidents = JsonAsync(Incidents, cancellationToken);
        await Task.WhenAll((Task)incidents, products, ranges);
        return GcpStatusRules.Parse(await incidents, await products, await ranges);
    }
}

/// <summary>Reads the status page's JSON. Pure, so it's unit tested.</summary>
public static partial class GcpStatusRules
{
    public const string Site = "https://status.cloud.google.com";

    /// <summary>The updates are Markdown; the page shows plain text.</summary>
    [GeneratedRegex(@"^#+\s*|\*\*", RegexOptions.Multiline)]
    private static partial Regex Markup();

    public static PublicStatus Parse(string incidents, string? products, string? ranges)
    {
        using var doc = JsonDocument.Parse(incidents);
        var events = (doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Select(Event).Where(e => e.Id.Length > 0).OrderByDescending(e => e.Updated).ToList();

        // Incidents name their regions in full, so those win over the bare ids.
        var regions = new Dictionary<string, PublicRegion>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in events.SelectMany(e => e.Regions).Concat(Names(ranges, "prefixes", "scope").Select(id => new PublicRegion(id, ""))))
            regions.TryAdd(r.Id, r);

        return new PublicStatus(events,
            Names(products, "products", "title").Concat(events.SelectMany(e => e.Services)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList(),
            regions.Values.Where(r => !r.IsGlobal).OrderBy(r => r.Id, StringComparer.Ordinal).ToList(), default);
    }

    private static IReadOnlyList<string> Names(string? json, string list, string name)
    {
        if (json is null)
            return [];
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Items(list).Select(p => p.Text(name)).Where(n => n.Length > 0).Distinct().ToList();
    }

    private static PublicEvent Event(JsonElement e)
    {
        var end = e.Time("end");
        var impact = e.Text("status_impact");
        var regions = e.Items("currently_affected_locations").Concat(end is null ? [] : e.Items("previously_affected_locations"))
            .Select(l => new PublicRegion(l.Text("id"), l.Text("title"))).Where(r => r.Id.Length > 0).DistinctBy(r => r.Id).ToList();
        return new PublicEvent(e.Text("id"), string.Join(' ', e.Text("external_desc").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            impact == "SERVICE_OUTAGE" || e.Text("severity") == "high" ? Severity.Error : impact == "SERVICE_DISRUPTION" ? Severity.Warning : Severity.Info, end is null)
        {
            Impact = impact.Replace('_', ' ').ToLowerInvariant(),
            Start = e.Time("begin"),
            End = end,
            Updated = e.Time("modified"),
            Services = e.Items("affected_products").Select(p => p.Text("title")).Where(t => t.Length > 0).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToList(),
            Regions = regions,
            Updates = e.Items("updates").Select(u => new PublicUpdate(u.Time("when") ?? default, Markup().Replace(u.Text("text"), "").Trim())).OrderByDescending(u => u.At).ToList(),
            Link = e.Text("uri") is { Length: > 0 } uri ? $"{Site}/{uri}" : Site,
        };
    }
}
