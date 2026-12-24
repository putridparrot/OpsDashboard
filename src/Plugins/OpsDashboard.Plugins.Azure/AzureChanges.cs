using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// App Configuration settings and feature flags, and Key Vault secrets and certificates, added or changed in the range: a
/// common cause of incidents that the resource change log doesn't show. Values are never read: settings are listed without
/// them, feature flags only say on or off, and Key Vault is read from metadata.
/// </summary>
public sealed class AzureConfigChanges(ResourceGraphClient graph, AzureScopeDiscovery discovery, TokenCredential credential) : IChangeFeed
{
    private const int MaxPages = 20;
    private const int Parallel = 4;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public string Name => AzureChangeGraph.ConfigChangesSource;

    public async Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var changes = new List<ChangeEvent>();
        var blindSpots = new List<BlindSpot>();
        using var gate = new SemaphoreSlim(Parallel);
        if (environment.ScopesFor(ProviderNames.Azure) is { Count: > 0 } scopes)
        {
            var (reachable, spots) = await AzureAccess.ReachableAsync(discovery, scopes, Name, cancellationToken);
            blindSpots.AddRange(spots);
            var subscriptions = ResourceGraph.SubscriptionIds(reachable);
            if (subscriptions.Count == 0)
                return new ProviderResult<IReadOnlyList<ChangeEvent>>([], blindSpots);

            var (pages, _, _) = await graph.QueryAsync(AzureChangeGraph.ConfigStoresQuery(reachable), subscriptions, 200, cancellationToken);
            var stores = pages.SelectMany(AzureChangeGraph.ParseConfigStores).ToList();
            var results = await Task.WhenAll(stores.Select(async store =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    return (Changes: await ReadStoreAsync(store, environment.Name, from, to, cancellationToken), BlindSpot: (BlindSpot?)null);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                {
                    var why = AzureChangeGraph.NoConfigAccess(store);
                    return (Changes: (IReadOnlyList<ChangeEvent>)[], BlindSpot: new BlindSpot(Name, store.Name, why.Summary, why));
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    var reason = ex is TaskCanceledException ? "It didn't answer within 30 seconds (private endpoint or firewall?)." : ex.Message;
                    return (Changes: (IReadOnlyList<ChangeEvent>)[], BlindSpot: new BlindSpot(Name, store.Name, reason));
                }
                finally
                {
                    gate.Release();
                }
            }));
            changes.AddRange(results.SelectMany(r => r.Changes));
            blindSpots.AddRange(results.Select(r => r.BlindSpot).OfType<BlindSpot>());
        }
        return new ProviderResult<IReadOnlyList<ChangeEvent>>(changes, blindSpots);
    }

    private async Task<IReadOnlyList<ChangeEvent>> ReadStoreAsync(AzureChangeGraph.ConfigStore store, string environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (store.Type == AzureChangeGraph.KeyVaultType)
        {
            var secrets = await ListAsync($"{store.Endpoint}/secrets?api-version=7.4", store.Endpoint, "https://vault.azure.net/.default", null, cancellationToken);
            var certificates = await ListAsync($"{store.Endpoint}/certificates?api-version=7.4", store.Endpoint, "https://vault.azure.net/.default", null, cancellationToken);
            return secrets.Select(s => AzureChangeGraph.FromVaultItem(s, "secret", store, environment, from, to))
                .Concat(certificates.Select(c => AzureChangeGraph.FromVaultItem(c, "certificate", store, environment, from, to)))
                .OfType<ChangeEvent>()
                .ToList();
        }

        // Revisions come newest first, so stop at the first page that reaches back past the range.
        bool ReachedStart(JsonElement item) =>
            AzureChangeGraph.FromRevision(item, store, environment) is { } change && change.At < from;
        var settings = await ListAsync(store.Endpoint + AzureChangeGraph.RevisionsPath(false), store.Endpoint, "https://azconfig.io/.default", ReachedStart, cancellationToken);
        var flags = await ListAsync(store.Endpoint + AzureChangeGraph.RevisionsPath(true), store.Endpoint, "https://azconfig.io/.default", ReachedStart, cancellationToken);
        return settings.Where(s => !(s.TryGetProperty("key", out var k) && (k.GetString() ?? "").StartsWith(AzureChangeGraph.FeatureFlagPrefix, StringComparison.OrdinalIgnoreCase)))
            .Concat(flags)
            .Select(r => AzureChangeGraph.FromRevision(r, store, environment))
            .OfType<ChangeEvent>()
            .Where(c => c.At >= from && c.At <= to)
            .ToList();
    }

    /// <summary>Follows pages of a data-plane list (<c>value</c> or <c>items</c>) up to a limit. Read-only GETs.</summary>
    private async Task<IReadOnlyList<JsonElement>> ListAsync(string url, string endpoint, string scope, Func<JsonElement, bool>? stopAfterPage, CancellationToken cancellationToken)
    {
        var token = (await credential.GetTokenAsync(new TokenRequestContext([scope]), cancellationToken)).Token;
        var items = new List<JsonElement>();
        string? next = url;
        for (var page = 0; next is not null && page < MaxPages; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await Http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"{(int)response.StatusCode} {response.ReasonPhrase}: {ErrorMessage(body)}", null, response.StatusCode);

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var list = root.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Array ? v
                : root.TryGetProperty("items", out var i) && i.ValueKind == JsonValueKind.Array ? i
                : default;
            var stop = false;
            if (list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    items.Add(item.Clone());
                    stop |= stopAfterPage?.Invoke(item) == true;
                }
            }
            var linkHeader = response.Headers.TryGetValues("Link", out var links) ? string.Join(",", links) : null;
            next = stop ? null : AzureChangeGraph.NextLink(root, linkHeader, endpoint);
        }
        return items;
    }

    private static string ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message))
                return message.GetString() ?? body;
            if (root.TryGetProperty("detail", out var detail))
                return detail.GetString() ?? body;
        }
        catch (JsonException)
        {
        }
        return body.Length > 200 ? body[..200] : body;
    }
}
