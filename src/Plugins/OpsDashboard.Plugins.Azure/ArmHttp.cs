using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Plain HTTP reads of Azure Resource Manager, Key Vault metadata and Microsoft Graph with your own sign-in's short-lived
/// tokens. GETs, plus the few POSTs Azure uses for reading (Data Factory's run queries): nothing here changes anything.
/// </summary>
public sealed class ArmHttp
{
    public const string ArmScope = "https://management.azure.com/.default";
    private const int DefaultMaxPages = 20;
    private const string RetryAfter = "RetryAfter";
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly TokenCredential _credential;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly Dictionary<string, AccessToken> _tokens = [];

    public ArmHttp(TokenCredential credential) : this(credential, Shared)
    {
    }

    internal ArmHttp(TokenCredential credential, HttpClient http)
    {
        _credential = credential;
        _http = http;
    }

    /// <summary>A paged JSON list: <c>value</c>, followed through <c>nextLink</c> or <c>@odata.nextLink</c>.</summary>
    public async Task<IReadOnlyList<JsonElement>> GetPagedAsync(string url, string scope, CancellationToken cancellationToken, int maxPages = DefaultMaxPages)
    {
        var token = await TokenAsync(scope, cancellationToken);
        var all = new List<JsonElement>();
        var pages = 0;
        for (string? next = url; next is not null && pages++ < maxPages;)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var doc = await SendAsync(request, cancellationToken);
            if (doc.RootElement.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
                all.AddRange(value.EnumerateArray().Select(v => v.Clone()));
            next = AzureHealthGraph.Str(doc.RootElement, "nextLink") is { Length: > 0 } n ? n
                : AzureHealthGraph.Str(doc.RootElement, "@odata.nextLink") is { Length: > 0 } o ? o
                : null;
        }
        return all;
    }

    /// <summary>A POST that only reads (e.g. Data Factory's queryPipelineRuns). Returns the response's root.</summary>
    /// <param name="throttledRetries">How often to try again when Azure answers 429, waiting as long as it asks (at most 30 seconds, as other checks wait too).</param>
    public async Task<JsonElement> PostReadAsync(string url, string body, CancellationToken cancellationToken, int throttledRetries = 0)
    {
        for (var attempt = 1; ; attempt++)
        {
            var token = await TokenAsync(ArmScope, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            try
            {
                using var doc = await SendAsync(request, cancellationToken);
                return doc.RootElement.Clone();
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests && attempt <= throttledRetries)
            {
                var wait = ex.Data[RetryAfter] as TimeSpan? ?? TimeSpan.FromSeconds(15 * attempt);
                await Task.Delay(wait < MaxWait ? wait : MaxWait, cancellationToken);
            }
        }
    }

    /// <summary>How long a 429 asks to wait: the standard header, or the ones Cost Management uses.</summary>
    private static TimeSpan? Wait(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
            return delta;
        var seconds = response.Headers.Where(h => h.Key.EndsWith("retry-after", StringComparison.OrdinalIgnoreCase))
            .SelectMany(h => h.Value).Select(v => int.TryParse(v, out var s) ? s : (int?)null).Max();
        return seconds is { } n ? TimeSpan.FromSeconds(n) : null;
    }

    /// <summary>
    /// The CLI credentials don't cache: each token they give starts an <c>az</c> process. So a token is kept in memory
    /// until shortly before it expires, or until Azure rejects it (e.g. you signed in as someone else).
    /// </summary>
    internal async Task<string> TokenAsync(string scope, CancellationToken cancellationToken)
    {
        await _tokenGate.WaitAsync(cancellationToken);
        try
        {
            if (!_tokens.TryGetValue(scope, out var token) || token.ExpiresOn < DateTimeOffset.UtcNow.AddMinutes(5))
                _tokens[scope] = token = await _credential.GetTokenAsync(new TokenRequestContext([scope]), cancellationToken);
            return token.Token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    internal async Task ForgetTokensAsync(CancellationToken cancellationToken)
    {
        await _tokenGate.WaitAsync(cancellationToken);
        _tokens.Clear();
        _tokenGate.Release();
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _http.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            await ForgetTokensAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{(int)response.StatusCode}: {ErrorMessage(text)}", null, response.StatusCode) { Data = { [RetryAfter] = Wait(response) } };
        return JsonDocument.Parse(text);
    }

    /// <summary>Azure's error message, with its codes (e.g. "Forbidden (ForbiddenByFirewall)"): they say which kind of refusal it is.</summary>
    public static string ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("error", out var error) || !error.TryGetProperty("message", out var m))
                return body.Length > 300 ? body[..300] : body;
            var codes = new[] { AzureHealthGraph.Str(error, "code"), error.TryGetProperty("innererror", out var inner) ? AzureHealthGraph.Str(inner, "code") : "" }
                .Where(c => c.Length > 0).Distinct().ToList();
            var message = m.GetString() ?? "";
            return codes.Count == 0 ? message : $"{message} ({string.Join(", ", codes)})";
        }
        catch (JsonException)
        {
            return body.Length > 200 ? body[..200] : body;
        }
    }

    /// <summary>One line on why a read failed, for a blind spot.</summary>
    public static string Reason(Exception ex, string needs) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } h => $"No permission ({needs}), or a firewall blocks this network. Azure said: {h.Message.Split('\n')[0]}",
        TaskCanceledException => "It didn't answer within 30 seconds (private endpoint or firewall?).",
        _ => ex.Message.Split('\n')[0],
    };

    public static bool IsReadFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or JsonException || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested;

    /// <summary>The rows of Resource Graph result pages.</summary>
    public static IReadOnlyList<JsonElement> Rows(IEnumerable<string> pages)
    {
        var rows = new List<JsonElement>();
        foreach (var page in pages)
        {
            using var doc = JsonDocument.Parse(page);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                rows.AddRange(doc.RootElement.EnumerateArray().Select(r => r.Clone()));
        }
        return rows;
    }
}
