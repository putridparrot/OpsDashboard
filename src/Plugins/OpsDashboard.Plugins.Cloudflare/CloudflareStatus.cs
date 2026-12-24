using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Cloudflare;

public enum ComponentState
{
    Operational,
    Maintenance,
    Unknown,
    Degraded,
    PartialOutage,
    MajorOutage,
}

/// <summary>One line of the status page: a Cloudflare service (Workers, DNS…) or a data centre.</summary>
public sealed record CloudflareComponent(string Id, string Name, ComponentState State, string? GroupId, bool IsDataCentre)
{
    /// <summary>Not working fully; maintenance doesn't count.</summary>
    public bool InTrouble => State is ComponentState.Degraded or ComponentState.PartialOutage or ComponentState.MajorOutage;
}

/// <summary>A group of data centres, e.g. "Europe".</summary>
public sealed record CloudflareRegion(string Id, string Name);

public sealed record CloudflareUpdate(DateTimeOffset At, string Status, string Text);

/// <summary>An incident or a maintenance window, as Cloudflare published it.</summary>
public sealed record CloudflareIncident(string Id, string Name, string Status, string Impact, bool IsMaintenance)
{
    public DateTimeOffset? Start { get; init; }
    public DateTimeOffset? End { get; init; }
    public DateTimeOffset? Updated { get; init; }
    public IReadOnlyList<CloudflareComponent> Components { get; init; } = [];

    /// <summary>Newest first.</summary>
    public IReadOnlyList<CloudflareUpdate> Updates { get; init; } = [];

    public bool Active => Status is not ("resolved" or "postmortem" or "completed");

    public string Link => $"{CloudflareStatusClient.Site}/incidents/{Uri.EscapeDataString(Id)}";

    public IEnumerable<string> Services => Components.Where(c => !c.IsDataCentre).Select(c => c.Name);

    public IEnumerable<string> DataCentres => Components.Where(c => c.IsDataCentre).Select(c => c.Name);

    /// <summary>Cloudflare's own grading: critical, major, minor or none.</summary>
    public Severity Severity => Impact switch
    {
        "critical" => Severity.Critical,
        "major" => Severity.Error,
        "minor" => Severity.Warning,
        _ => Severity.Info,
    };
}

public sealed record CloudflareStatus(string Description, IReadOnlyList<CloudflareRegion> Regions, IReadOnlyList<CloudflareComponent> Components,
    IReadOnlyList<CloudflareIncident> Incidents, DateTimeOffset At)
{
    /// <summary>What couldn't be read, when the rest could.</summary>
    public IReadOnlyList<BlindSpot> BlindSpots { get; init; } = [];

    public IEnumerable<CloudflareComponent> Services => Components.Where(c => !c.IsDataCentre);

    public IEnumerable<CloudflareComponent> DataCentres => Components.Where(c => c.IsDataCentre);
}

/// <summary>Which parts of Cloudflare matter to you. Kept with the app's settings, so exported and imported with them.</summary>
public sealed class CloudflareSettings
{
    public bool AllServices { get; set; } = true;

    /// <summary>Component ids; used when <see cref="AllServices"/> is off.</summary>
    public List<string> Services { get; set; } = [];

    /// <summary>Ids of data centres, or of whole regions. None by default: with about 350 of them, some are always in maintenance.</summary>
    public List<string> DataCentres { get; set; } = [];

    public bool Follows(CloudflareComponent c) => c.IsDataCentre
        ? DataCentres.Contains(c.Id) || c.GroupId is not null && DataCentres.Contains(c.GroupId)
        : AllServices || Services.Contains(c.Id);

    /// <summary>It affects something followed, or doesn't say what it affects.</summary>
    public bool Follows(CloudflareIncident i) => i.Components.Count == 0 || i.Components.Any(Follows);
}

/// <summary>Reads the status page's JSON and says what matters. Pure, so it's unit tested.</summary>
public static partial class CloudflareStatusRules
{
    /// <summary>Data centres are named like "London, United Kingdom - (LHR)".</summary>
    [GeneratedRegex(@"- \([A-Z]{3}\)\s*$")]
    private static partial Regex DataCentreName();

    [GeneratedRegex(@"<br\s*/?>|</p>|</li>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tag();

    /// <param name="summary">summary.json: everything's state now, open incidents and maintenance.</param>
    /// <param name="incidents">incidents.json: the latest 50, including resolved ones.</param>
    /// <param name="maintenance">scheduled-maintenances.json: the latest 50, including finished ones.</param>
    public static CloudflareStatus Parse(string summary, string? incidents, string? maintenance, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(summary);
        var root = doc.RootElement;
        var raw = List(root, "components").Select(c => (Id: Text(c, "id"), Name: Text(c, "name"), Status: Text(c, "status"), GroupId: Optional(c, "group_id"),
            IsGroup: c.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.True)).Where(c => c.Id.Length > 0).ToList();

        // A group whose members are mostly named like data centres is a region, so one oddly named data centre isn't taken for a service.
        var regionIds = raw.Where(c => c is { IsGroup: false, GroupId: not null }).GroupBy(c => c.GroupId!)
            .Where(g => g.Count(c => DataCentreName().IsMatch(c.Name)) * 2 > g.Count()).Select(g => g.Key).ToHashSet();
        var components = raw.Where(c => !c.IsGroup)
            .Select(c => new CloudflareComponent(c.Id, c.Name, State(c.Status), c.GroupId,
                c.GroupId is not null ? regionIds.Contains(c.GroupId) : DataCentreName().IsMatch(c.Name)))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var byId = components.ToDictionary(c => c.Id);

        var events = new List<CloudflareIncident>();
        Add(root, "incidents", false);
        Add(root, "scheduled_maintenances", true);
        AddDocument(incidents, "incidents", false);
        AddDocument(maintenance, "scheduled_maintenances", true);

        return new CloudflareStatus(
            root.TryGetProperty("status", out var status) ? Text(status, "description") : "",
            raw.Where(c => c.IsGroup && regionIds.Contains(c.Id)).Select(c => new CloudflareRegion(c.Id, c.Name)).ToList(),
            components,
            events.DistinctBy(e => e.Id).OrderByDescending(e => e.Updated).ToList(),
            now);

        void AddDocument(string? json, string name, bool isMaintenance)
        {
            if (json is null)
                return;
            using var d = JsonDocument.Parse(json);
            Add(d.RootElement, name, isMaintenance);
        }

        void Add(JsonElement from, string name, bool isMaintenance) =>
            events.AddRange(List(from, name).Select(e => Incident(e, isMaintenance, byId)).Where(e => e.Id.Length > 0));
    }

    private static CloudflareIncident Incident(JsonElement e, bool isMaintenance, Dictionary<string, CloudflareComponent> known) =>
        new(Text(e, "id"), Text(e, "name"), Text(e, "status"), Text(e, "impact"), isMaintenance)
        {
            Start = isMaintenance ? Time(e, "scheduled_for") : Time(e, "started_at") ?? Time(e, "created_at"),
            End = isMaintenance ? Time(e, "scheduled_until") : Time(e, "resolved_at"),
            Updated = Time(e, "updated_at"),
            Components = List(e, "components")
                .Where(c => !(c.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.True))
                .Select(c => known.GetValueOrDefault(Text(c, "id"))
                    ?? new CloudflareComponent(Text(c, "id"), Text(c, "name"), State(Text(c, "status")), Optional(c, "group_id"), DataCentreName().IsMatch(Text(c, "name"))))
                .ToList(),
            Updates = List(e, "incident_updates")
                .Select(u => new CloudflareUpdate(Time(u, "display_at") ?? Time(u, "created_at") ?? default, Words(Text(u, "status")), PlainText(Text(u, "body"))))
                .OrderByDescending(u => u.At).ToList(),
        };

    public static ComponentState State(string status) => status switch
    {
        "operational" => ComponentState.Operational,
        "under_maintenance" => ComponentState.Maintenance,
        "degraded_performance" => ComponentState.Degraded,
        "partial_outage" => ComponentState.PartialOutage,
        "major_outage" => ComponentState.MajorOutage,
        _ => ComponentState.Unknown,
    };

    public static string Label(ComponentState state) => state switch
    {
        ComponentState.Operational => "operational",
        ComponentState.Maintenance => "in maintenance",
        ComponentState.Degraded => "degraded",
        ComponentState.PartialOutage => "partial outage",
        ComponentState.MajorOutage => "major outage",
        _ => "unknown",
    };

    /// <summary>What's followed, as provider health events: what's active, plus what changed since <paramref name="since"/>.</summary>
    public static IReadOnlyList<HealthEvent> Events(CloudflareStatus status, CloudflareSettings settings, DateTimeOffset since) =>
        status.Incidents.Where(i => settings.Follows(i) && (i.Active || i.Updated >= since))
            .Select(i => new HealthEvent(ProviderNames.Cloudflare, i.Id, i.IsMaintenance ? HealthEventKind.PlannedMaintenance : HealthEventKind.ServiceIssue,
                $"Cloudflare: {i.Name}", i.Active, CloudflareHealth.Source)
            {
                Summary = i.Updates.FirstOrDefault()?.Text ?? "",
                Start = i.Start,
                End = i.End,
                LastUpdated = i.Updated,
                Services = i.Services.ToList(),
                Regions = i.DataCentres.ToList(),
                TrackingId = i.Id,
                Severity = i.IsMaintenance ? Severity.Info : i.Severity,
                Link = i.Link,
            })
            .ToList();

    /// <summary>Followed services and data centres in trouble that no open incident already covers (so one problem isn't raised twice).</summary>
    public static IReadOnlyList<CloudflareComponent> Unexplained(CloudflareStatus status, CloudflareSettings settings)
    {
        var covered = status.Incidents.Where(i => i is { Active: true, IsMaintenance: false }).SelectMany(i => i.Components).Select(c => c.Id).ToHashSet();
        return status.Components.Where(c => c.InTrouble && settings.Follows(c) && !covered.Contains(c.Id)).ToList();
    }

    private static string Words(string status) => status.Replace('_', ' ');

    /// <summary>Updates can hold simple HTML.</summary>
    internal static string PlainText(string html) =>
        WebUtility.HtmlDecode(Tag().Replace(LineBreak().Replace(html, "\n"), "")).Trim();

    private static IEnumerable<JsonElement> List(JsonElement e, string name) =>
        e.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static string Text(JsonElement e, string name) => Optional(e, name) ?? "";

    private static string? Optional(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var at) ? at : null;
}
