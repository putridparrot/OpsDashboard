using System.Text.Json;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Plugins.Aws;

/// <summary>AWS's public Health Dashboard: what's open now, past events, and the services and regions there are.</summary>
public sealed class AwsStatus : PublicStatusSource
{
    public const string Current = "https://health.aws.amazon.com/public/currentevents";

    // The files the dashboard itself loads; not documented, so both are optional.
    internal const string History = "https://history-events-us-west-2-prod.s3.amazonaws.com/historyevents.json";
    internal const string Services = "https://servicedata-us-west-2-prod.s3.amazonaws.com/services.json";

    public AwsStatus(ExplanationEngine explanations, SettingsService settings, TimeProvider time) : base(null, explanations, settings, time)
    {
    }

    internal AwsStatus(HttpClient http, ExplanationEngine explanations, SettingsService settings, TimeProvider time) : base(http, explanations, settings, time)
    {
    }

    public override string Provider => ProviderNames.Aws;

    public override string DisplayName => "AWS";

    public override string Site => AwsStatusRules.Site;

    public override IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes) => [$"curl {Current} | iconv -f UTF-16 -t UTF-8"];

    protected override async Task<PublicStatus> ReadAsync(Gaps gaps, CancellationToken cancellationToken)
    {
        var history = OptionalAsync(History, "past events", gaps, cancellationToken);
        var services = OptionalAsync(Services, "list of regions and services", gaps, cancellationToken, catalog: true);
        var current = JsonAsync(Current, cancellationToken);
        await Task.WhenAll((Task)current, history, services);
        return AwsStatusRules.Parse(await current, await history, await services);
    }
}

/// <summary>Reads the dashboard's JSON. Pure, so it's unit tested.</summary>
public static class AwsStatusRules
{
    public const string Site = "https://health.aws.amazon.com/health/status";

    /// <summary>What an open event's title starts with once it's over.</summary>
    private const string ResolvedMark = "[RESOLVED]";

    /// <param name="current">An array of events.</param>
    /// <param name="history">Arrays of events by service and region, e.g. "ec2-us-east-1".</param>
    /// <param name="services">Every service in every region.</param>
    public static PublicStatus Parse(string current, string? history, string? services)
    {
        var serviceNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var regions = new Dictionary<string, PublicRegion>(StringComparer.OrdinalIgnoreCase);
        if (services is not null)
        {
            using var doc = JsonDocument.Parse(services);
            foreach (var s in Array(doc.RootElement))
            {
                serviceNames.TryAdd(s.Text("service"), s.Text("service_name"));
                if (s.Text("region_id") is { Length: > 0 } id)
                    regions.TryAdd(id, new PublicRegion(id, s.Text("region_name")));
            }
        }

        var events = new List<PublicEvent>();
        using (var doc = JsonDocument.Parse(current))
            events.AddRange(Array(doc.RootElement).Select(e => Event(e, e.Text("service"), open: true, serviceNames, regions)));
        if (history is not null)
        {
            using var doc = JsonDocument.Parse(history);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                events.AddRange(doc.RootElement.EnumerateObject().SelectMany(p => Array(p.Value).Select(e => Event(e, p.Name, open: false, serviceNames, regions))));
        }

        // An open event can be in the history too: the open one says how things are now.
        events = events.Where(e => e.Id.Length > 0).DistinctBy(e => e.Id).OrderByDescending(e => e.Updated).ToList();
        foreach (var r in events.SelectMany(e => e.Regions))
            regions.TryAdd(r.Id, r);
        return new PublicStatus(events,
            serviceNames.Values.Concat(events.SelectMany(e => e.Services)).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList(),
            regions.Values.Where(r => !r.IsGlobal).OrderBy(r => r.Id, StringComparer.Ordinal).ToList(), default);
    }

    private static PublicEvent Event(JsonElement e, string serviceKey, bool open, Dictionary<string, string> serviceNames, Dictionary<string, PublicRegion> regions)
    {
        var log = e.Items("event_log").Select(l => (At: l.UnixTime("timestamp"), Status: l.Number("status"), Title: l.Text("summary"), Message: l.Text("message")))
            .Where(l => l.At is not null).OrderByDescending(l => l.At).ToList();
        var title = e.Text("summary").Trim();
        var over = title.StartsWith(ResolvedMark, StringComparison.OrdinalIgnoreCase);
        if (over)
            title = title[ResolvedMark.Length..].Trim();
        var active = open && !over && (log.Count == 0 || log[0].Status != 0);

        // Per service: how it is now and the worst it was; 0 is fine again.
        var impacted = e.TryGetProperty("impacted_services", out var list) && list.ValueKind == JsonValueKind.Object
            ? list.EnumerateObject().Select(s => (Name: s.Value.Text("service_name"), Now: s.Value.Number("current"), Worst: s.Value.Number("max"))).ToList() : [];
        var names = impacted.Where(s => !active || s.Now > 0).Select(s => s.Name).Where(n => n.Length > 0).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        if (names.Count == 0 && !serviceKey.StartsWith("multipleservices", StringComparison.OrdinalIgnoreCase)
            && (e.Text("service_name") is { Length: > 0 } own ? own : serviceNames.GetValueOrDefault(serviceKey)) is { Length: > 0 } one)
            names = [one];

        var level = active ? e.Number("status") : log.Select(l => l.Status).Concat(impacted.Select(s => s.Worst)).Append(e.Number("status")).Max();
        var region = Region(e, regions);
        return new PublicEvent(e.Text("arn"), region is null || region.IsGlobal ? title : $"{title}, {region.Label}",
            level >= 3 ? Severity.Error : Severity.Warning, active) // AWS calls most events "informational", even rising error rates: never less than a warning
        {
            Impact = level switch { >= 3 => "service disruption", 2 => "service degradation", _ => "informational" },
            Start = e.UnixTime("date"),
            End = active || log.Count == 0 ? null : log[0].At,
            Updated = log.Count > 0 ? log[0].At : e.UnixTime("date"),
            Services = names,
            Regions = region is null ? [] : [region],
            Updates = log.Select(l => new PublicUpdate(l.At!.Value, l.Title.Length > 0 && !l.Message.StartsWith(l.Title, StringComparison.Ordinal) ? $"{l.Title}\n{l.Message}" : l.Message)).ToList(),
            Link = Site,
        };
    }

    /// <summary>From the event's id: arn:aws:health:REGION::event/…</summary>
    private static PublicRegion? Region(JsonElement e, Dictionary<string, PublicRegion> regions) =>
        e.Text("arn").Split(':') is [_, _, _, { Length: > 0 } id, ..]
            ? regions.GetValueOrDefault(id) ?? new PublicRegion(id, e.Text("region_name")) : null;

    private static IEnumerable<JsonElement> Array(JsonElement e) => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];
}
