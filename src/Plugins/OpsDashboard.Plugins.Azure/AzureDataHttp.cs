using System.Net;
using System.Net.Http.Headers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Requests to a service's own endpoint (AI Search, Blob storage) with your sign-in's token or a key. Only to that service's
/// hosts, and redirects aren't followed, so neither can end up elsewhere.
/// </summary>
public sealed class AzureDataHttp
{
    public const string SearchScope = "https://search.azure.com/.default";
    public const string StorageScope = "https://storage.azure.com/.default";
    private static readonly string[] Hosts = [".search.windows.net", ".blob.core.windows.net", ".blob.storage.azure.net"];

    // No overall time limit, as a download may take long: SendAsync limits the wait for the answer instead.
    private static readonly HttpClient Shared = new(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(30);
    private readonly ArmHttp _arm;
    private readonly HttpClient _http;

    public AzureDataHttp(ArmHttp arm) : this(arm, Shared)
    {
    }

    internal AzureDataHttp(ArmHttp arm, HttpClient http)
    {
        _arm = arm;
        _http = http;
    }

    /// <summary>Sends with your sign-in's token, or with an api-key. The caller reads the status and disposes the response.</summary>
    /// <param name="wholeBody">Also wait for the whole body within the time limit; false for downloads.</param>
    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string scope, string? apiKey, CancellationToken cancellationToken, bool wholeBody = true)
    {
        var host = request.RequestUri?.Host ?? "";
        if (!IsServiceHost(request.RequestUri))
            throw new HttpRequestException($"{host} isn't an Azure AI Search or Blob storage address, so nothing was sent to it.");
        if (apiKey is null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _arm.TokenAsync(scope, cancellationToken));
        else
            request.Headers.Add("api-key", apiKey);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(AnswerWithin);
        try
        {
            var response = await _http.SendAsync(request, wholeBody ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && apiKey is null)
                await _arm.ForgetTokensAsync(cancellationToken);
            return response;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{host} didn't answer within {AnswerWithin.TotalSeconds:0} seconds. It may only be reachable through a private endpoint (VPN), or a firewall drops the traffic.");
        }
    }

    public static bool IsServiceHost(Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "" } && Hosts.Any(h => uri.Host.EndsWith(h, StringComparison.OrdinalIgnoreCase));
}
