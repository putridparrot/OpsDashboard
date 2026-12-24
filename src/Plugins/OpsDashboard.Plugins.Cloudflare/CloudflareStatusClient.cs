using System.Text.Json;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Plugins.Cloudflare;

/// <summary>
/// Reads Cloudflare's public status page. No sign-in, and nothing about you or your settings is sent. The result is shared for a
/// minute, so the page, the background check and the Timeline don't each ask again.
/// </summary>
public sealed class CloudflareStatusClient
{
    public const string Site = "https://www.cloudflarestatus.com";
    public const string Api = Site + "/api/v2/";
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);

    private static readonly HttpClient Shared = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10), AutomaticDecompression = System.Net.DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private readonly HttpClient _http;
    private readonly ExplanationEngine _explanations;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _one = new(1, 1);

    public CloudflareStatusClient(ExplanationEngine explanations, TimeProvider time) : this(Shared, explanations, time)
    {
    }

    internal CloudflareStatusClient(HttpClient http, ExplanationEngine explanations, TimeProvider time) => (_http, _explanations, _time) = (http, explanations, time);

    /// <summary>The last status read, for the Overview card.</summary>
    public CloudflareStatus? Latest { get; private set; }

    public async Task<CloudflareStatus> GetAsync(CancellationToken cancellationToken, bool force = false)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            if (!force && Latest is { } latest && _time.GetUtcNow() - latest.At < Fresh)
                return latest;

            var gaps = new List<BlindSpot>();
            var incidents = OptionalAsync("incidents.json", "recent incidents");
            var maintenance = OptionalAsync("scheduled-maintenances.json", "recent maintenance");
            var summary = ReadAsync("summary.json", cancellationToken);
            await Task.WhenAll((Task)summary, incidents, maintenance);
            return Latest = CloudflareStatusRules.Parse(await summary, await incidents, await maintenance, _time.GetUtcNow()) with { BlindSpots = gaps };

            // The summary has everything that's open now; without the others only the history is missing.
            async Task<string?> OptionalAsync(string file, string what)
            {
                try
                {
                    return await ReadAsync(file, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    var why = _explanations.Explain(ex, $"Reading Cloudflare's {what}");
                    lock (gaps)
                        gaps.Add(new BlindSpot(CloudflareHealth.Source, what, why.Summary, why));
                    return null;
                }
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<string> ReadAsync(string file, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(Api + file, cancellationToken);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            using var _ = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw new ExplainedException(new Explanation("cloudflare.not-json", "The answer wasn't Cloudflare's status",
                "Something answered with a web page instead of the status data: usually a proxy or a network sign-in page.",
                ["Open the status page in a browser on this machine.", "Check your proxy or VPN."], $"curl {Api}{file}"));
        }
        return text;
    }
}
