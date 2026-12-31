using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Core.Health;

public sealed record PublicRegion(string Id, string Name)
{
    /// <summary>Not a place: it affects every region.</summary>
    public bool IsGlobal => Id.Equals("global", StringComparison.OrdinalIgnoreCase);

    public string Label => Name.Length == 0 || Name.Equals(Id, StringComparison.OrdinalIgnoreCase) ? Id
        : Name.Contains(Id, StringComparison.OrdinalIgnoreCase) ? Name : $"{Name} ({Id})";
}

public sealed record PublicUpdate(DateTimeOffset At, string Text);

/// <summary>One event from a cloud's public status page: it's about the cloud, not about your account.</summary>
public sealed record PublicEvent(string Id, string Title, Severity Severity, bool Active)
{
    /// <summary>The provider's own word for how bad it is, e.g. "service outage".</summary>
    public string Impact { get; init; } = "";
    public DateTimeOffset? Start { get; init; }
    public DateTimeOffset? End { get; init; }
    public DateTimeOffset? Updated { get; init; }
    public IReadOnlyList<string> Services { get; init; } = [];

    /// <summary>Empty when it isn't tied to a region.</summary>
    public IReadOnlyList<PublicRegion> Regions { get; init; } = [];

    /// <summary>Newest first.</summary>
    public IReadOnlyList<PublicUpdate> Updates { get; init; } = [];
    public string? Link { get; init; }
}

/// <param name="Services">Every service there is, to choose from.</param>
/// <param name="Regions">Every region there is, to choose from.</param>
public sealed record PublicStatus(IReadOnlyList<PublicEvent> Events, IReadOnlyList<string> Services, IReadOnlyList<PublicRegion> Regions, DateTimeOffset At)
{
    public IReadOnlyList<BlindSpot> BlindSpots { get; init; } = [];
}

/// <summary>Which parts of a cloud matter to you. Kept with the app's settings per provider, so exported and imported with them.</summary>
public sealed class PublicStatusSettings
{
    /// <summary>Region ids. None to begin with: a trouble spot in a region you don't use isn't your problem.</summary>
    public List<string> Regions { get; set; } = [];

    public bool AllServices { get; set; } = true;

    /// <summary>Service names; used when <see cref="AllServices"/> is off.</summary>
    public List<string> Services { get; set; } = [];

    /// <summary>It affects a region and a service you follow. An event that names no region (or no service) affects them all.</summary>
    public bool Follows(PublicEvent e) =>
        (e.Regions.Count == 0 || e.Regions.Any(r => r.IsGlobal || Regions.Contains(r.Id, StringComparer.OrdinalIgnoreCase)))
        && (AllServices || e.Services.Count == 0 || e.Services.Any(s => Services.Contains(s, StringComparer.OrdinalIgnoreCase)));
}

/// <summary>
/// Reads a cloud's public status page. No sign-in, and nothing about you or your settings is sent. The answer is shared for a
/// minute, so the page, the background check and the Timeline don't each ask again. What you follow becomes provider health.
/// </summary>
public abstract class PublicStatusSource(HttpClient? http, ExplanationEngine explanations, SettingsService settings, TimeProvider time) : IServiceHealthProvider
{
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);

    /// <summary>The lists of services and regions hardly change.</summary>
    private static readonly TimeSpan CatalogFresh = TimeSpan.FromHours(24);

    private static readonly HttpClient Shared = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10), AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private readonly HttpClient _http = http ?? Shared;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Dictionary<string, (string Text, DateTimeOffset At)> _catalog = [];

    public abstract string Provider { get; }

    /// <summary>The cloud's short name, e.g. "AWS".</summary>
    public abstract string DisplayName { get; }

    /// <summary>The status page people read.</summary>
    public abstract string Site { get; }

    public string SourceName => $"{DisplayName} status";

    public bool NeedsScopes => false;

    public PublicStatusSettings Settings => settings.Plugin<PublicStatusSettings>(Provider);

    /// <summary>The last status read, for the Overview card.</summary>
    public PublicStatus? Latest { get; private set; }

    public abstract IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes);

    protected abstract Task<PublicStatus> ReadAsync(Gaps gaps, CancellationToken cancellationToken);

    public async Task<PublicStatus> GetAsync(CancellationToken cancellationToken, bool force = false)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            if (!force && Latest is { } latest && time.GetUtcNow() - latest.At < Fresh)
                return latest;
            var gaps = new Gaps();
            var status = await ReadAsync(gaps, cancellationToken);
            return Latest = status with { At = time.GetUtcNow(), BlindSpots = gaps.All };
        }
        finally
        {
            _one.Release();
        }
    }

    public async Task<ProviderResult<IReadOnlyList<HealthEvent>>> ListEventsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan history, CancellationToken cancellationToken)
    {
        var status = await GetAsync(cancellationToken);
        var (follow, since) = (Settings, time.GetUtcNow() - history);
        return new ProviderResult<IReadOnlyList<HealthEvent>>(status.Events
            .Where(e => follow.Follows(e) && (e.Active || (e.Updated ?? e.End) >= since))
            .Select(ToHealthEvent).ToList(), status.BlindSpots);
    }

    /// <summary>Includes regions you don't follow: an error can name one of those.</summary>
    public IReadOnlyList<KnownEvent>? LastRead
    {
        get
        {
            if (Latest is not { } status)
                return null;
            var follow = Settings;
            return status.Events.Where(e => e.Active).Select(e => new KnownEvent(ToHealthEvent(e), follow.Follows(e), status.At)).ToList();
        }
    }

    private HealthEvent ToHealthEvent(PublicEvent e) => new(Provider, e.Id, HealthEventKind.ServiceIssue, $"{DisplayName}: {e.Title}", e.Active, SourceName)
    {
        Summary = e.Updates.FirstOrDefault()?.Text ?? "",
        Start = e.Start,
        End = e.End,
        LastUpdated = e.Updated,
        Services = e.Services,
        Regions = e.Regions.Select(r => r.Label).ToList(),
        TrackingId = e.Id,
        Severity = e.Severity,
        Link = e.Link,
    };

    /// <summary>Public status isn't about your resources.</summary>
    public Task<ProviderResult<IReadOnlyList<ResourceHealthStatus>>> ListUnhealthyResourcesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
        Task.FromResult(new ProviderResult<IReadOnlyList<ResourceHealthStatus>>([], []));

    /// <summary>What couldn't be read while the rest could.</summary>
    protected sealed class Gaps
    {
        private readonly List<BlindSpot> _all = [];

        public IReadOnlyList<BlindSpot> All
        {
            get { lock (_all) return _all.ToList(); }
        }

        public void Add(BlindSpot gap)
        {
            lock (_all)
                _all.Add(gap);
        }
    }

    /// <summary>JSON the page can do without: if it can't be read that's a blind spot, and null.</summary>
    protected async Task<string?> OptionalAsync(string url, string what, Gaps gaps, CancellationToken cancellationToken, bool catalog = false)
    {
        lock (_catalog)
        {
            if (catalog && _catalog.TryGetValue(url, out var kept) && time.GetUtcNow() - kept.At < CatalogFresh)
                return kept.Text;
        }
        try
        {
            var text = await JsonAsync(url, cancellationToken);
            if (catalog)
            {
                lock (_catalog)
                    _catalog[url] = (text, time.GetUtcNow());
            }
            return text;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var why = explanations.Explain(ex, $"Reading {DisplayName}'s {what}");
            gaps.Add(new BlindSpot(SourceName, what, why.Summary, why));
            return null;
        }
    }

    protected async Task<string> JsonAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(url, cancellationToken);
        if ((int)response.StatusCode is >= 400 and < 500 and not 429)
            throw new ExplainedException(new Explanation("status.moved", "The public status data wasn't there",
                $"{DisplayName} answered {(int)response.StatusCode}. This needs no permission, so the address has probably changed, or something on your network blocks it.",
                ["Open the status page in a browser on this machine.", "Look for a newer version of this app."], $"curl {url}"));
        response.EnsureSuccessStatusCode();
        var text = Decode(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        try
        {
            using var _ = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw new ExplainedException(new Explanation("status.not-json", $"The answer wasn't {DisplayName}'s status",
                "Something answered with a web page instead of the status data: usually a proxy or a network sign-in page.",
                ["Open the status page in a browser on this machine.", "Check your proxy or VPN."], $"curl {url}"));
        }
        return text;
    }

    /// <summary>AWS sends UTF-16 (big-endian, though its header doesn't say so) and files that stay gzipped; the text's own marks decide.</summary>
    internal static string Decode(byte[] bytes)
    {
        Stream stream = new MemoryStream(bytes);
        if (bytes is [0x1F, 0x8B, ..])
            stream = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}

/// <summary>Reading JSON whose shape isn't promised: anything missing or of another type reads as absent.</summary>
public static class LooseJson
{
    public static IEnumerable<JsonElement> Items(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    public static string Text(this JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        ? v.ValueKind switch { JsonValueKind.String => v.GetString()!, JsonValueKind.Number => v.GetRawText(), _ => "" } : "";

    public static int Number(this JsonElement e, string name) => int.TryParse(e.Text(name), out var n) ? n : 0;

    public static DateTimeOffset? Time(this JsonElement e, string name) =>
        DateTimeOffset.TryParse(e.Text(name), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    public static DateTimeOffset? UnixTime(this JsonElement e, string name) =>
        long.TryParse(e.Text(name), out var s) && s is > 0 and < 253_402_300_799 ? DateTimeOffset.FromUnixTimeSeconds(s) : null;
}
