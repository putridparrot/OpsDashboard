using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpsDashboard.Core.Data;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Azure AI Search with your sign-in: Reader shows indexes, counts and indexers; Search Index Data Reader allows searching
/// documents. A service that refuses your sign-in is only tried with a key when you turned that on (<see cref="SearchKeyPolicy"/>);
/// keys are kept in memory only, and everything here reads.
/// </summary>
public sealed class AzureSearch(ResourceGraphClient graph, AzureScopeDiscovery discovery, ArmHttp arm, AzureDataHttp http, SearchKeyPolicy policy) : ISearchProvider
{
    private const string Api = "api-version=2024-07-01";
    private const string ServiceType = "microsoft.search/searchservices";
    private const int Parallel = 6;
    private readonly ConcurrentDictionary<string, string> _queryKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _adminKeys = new(StringComparer.OrdinalIgnoreCase);

    public string Provider => ProviderNames.Azure;

    public string SourceName => "Azure AI Search";

    public async Task<ProviderResult<IReadOnlyList<SearchServiceInfo>>> ListServicesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var (rows, blindSpots) = await AzureFind.ResourcesAsync(graph, discovery, scopes, SourceName, ServiceType, "sku = tostring(sku.name)", cancellationToken);
        var services = rows.Select(r => new SearchServiceInfo(ProviderNames.Azure, AzureFind.S(r, "id"), AzureFind.S(r, "name"), $"{AzureFind.S(r, "name")}.search.windows.net") { Group = AzureFind.S(r, "resourceGroup") }).ToList();
        return new ProviderResult<IReadOnlyList<SearchServiceInfo>>(services, blindSpots)
        {
            Commands = services.Take(2).SelectMany(s => new[]
            {
                $"az search service show -g {s.Group} -n {s.Name}",
                $"az rest --resource https://search.azure.com --method get --url \"https://{s.Host}/indexes?{Api}\"",
                $"az rest --resource https://search.azure.com --method get --url \"https://{s.Host}/indexers?{Api}\"",
            }).ToList(),
        };
    }

    public async Task<IReadOnlyList<IndexStats>> GetIndexesAsync(SearchServiceInfo service, CancellationToken cancellationToken)
    {
        var names = AzureSearchJson.Items(await SendAsync(service, $"/indexes?{Api}&$select=name", null, cancellationToken)).Select(i => AzureFind.S(i, "name")).ToList();
        return await ForEachAsync(names, async name =>
        {
            var stats = await SendAsync(service, $"/indexes/{Uri.EscapeDataString(name)}/stats?{Api}", null, cancellationToken);
            return new IndexStats(name, AzureSearchJson.Long(stats, "documentCount"), AzureSearchJson.Long(stats, "storageSize"));
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<IndexerStatus>> GetIndexersAsync(SearchServiceInfo service, CancellationToken cancellationToken)
    {
        var indexers = AzureSearchJson.Items(await SendAsync(service, $"/indexers?{Api}&$select=name,targetIndexName", null, cancellationToken))
            .Select(i => (Name: AzureFind.S(i, "name"), Index: AzureFind.S(i, "targetIndexName"))).ToList();
        return await ForEachAsync(indexers, async i =>
            AzureSearchJson.Indexer(i.Name, i.Index, await SendAsync(service, $"/indexers/{Uri.EscapeDataString(i.Name)}/status?{Api}", null, cancellationToken)), cancellationToken);
    }

    public async Task<SearchStorage> GetStorageAsync(SearchServiceInfo service, CancellationToken cancellationToken) =>
        AzureSearchJson.Storage(await SendAsync(service, $"/servicestats?{Api}", null, cancellationToken));

    public async Task<SearchResult> SearchAsync(SearchServiceInfo service, string index, JsonObject body, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var root = await SendAsync(service, $"/indexes/{Uri.EscapeDataString(index)}/docs/search?{Api}", body.ToJsonString(), cancellationToken);
        return new SearchResult(root.TryGetProperty("@odata.count", out var c) && c.TryGetInt64(out var count) ? count : null,
            SearchRules.ToResult(AzureSearchJson.Items(root).ToList(), watch.Elapsed));
    }

    /// <param name="search">A document search's body (a POST); null for a GET.</param>
    private async Task<JsonElement> SendAsync(SearchServiceInfo service, string path, string? search, CancellationToken cancellationToken)
    {
        // A query key can only search documents, so it's no use for anything else. An admin key covers everything.
        var use = policy.Use;
        var useQueryKey = use == SearchKeyUse.QueryKeys && search is not null;
        var known = use == SearchKeyUse.AdminKeys ? _adminKeys.GetValueOrDefault(service.Id) : useQueryKey ? _queryKeys.GetValueOrDefault(service.Id) : null;
        var (root, status, message) = await OnceAsync(service, path, search, known, cancellationToken);
        if (root is { } answered)
            return answered;

        string? note = null;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            if (known is not null)
            {
                // The key was changed since: forget it, so the next try starts again.
                _adminKeys.TryRemove(service.Id, out _);
                _queryKeys.TryRemove(service.Id, out _);
                note = "It refused the key this app read earlier, which may have been regenerated: try again";
            }
            else if (use == SearchKeyUse.AdminKeys || useQueryKey)
            {
                if (await ReadKeyAsync(service, use, cancellationToken) is { } key)
                {
                    (root, status, message) = await OnceAsync(service, path, search, key, cancellationToken);
                    if (root is { } withKey)
                    {
                        (use == SearchKeyUse.AdminKeys ? _adminKeys : _queryKeys)[service.Id] = key;
                        return withKey;
                    }
                    note = "It refused your sign-in and its key";
                }
                else
                {
                    note = $"It refused your sign-in, and Azure refused to give your account its {(use == SearchKeyUse.AdminKeys ? "admin" : "query")} key, which needs Search Service Contributor";
                }
            }
            else
            {
                note = search is null
                    ? "It refused your sign-in, which needs Reader on the search service"
                    : "It refused your sign-in, which needs Search Index Data Reader to search documents";
            }
        }
        var text = $"{service.Host} answered HTTP {(int)status}: {message}{(note is null ? "" : $"\n{note}.")}";
        throw AzureDataKnowledge.Failure(search is null ? $"Reading {service.Name}" : $"Searching {service.Name}", text,
            $"az rest --resource https://search.azure.com --method {(search is null ? "get" : "post")} --url \"https://{service.Host}{path}\"{(search is null ? "" : $" --body \"{search.Replace("\"", "\\\"")}\"")}");
    }

    private async Task<(JsonElement? Root, HttpStatusCode Status, string Message)> OnceAsync(SearchServiceInfo service, string path, string? search, string? key, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(search is null ? HttpMethod.Get : HttpMethod.Post, $"https://{service.Host}{path}");
        if (search is not null)
            request.Content = new StringContent(search, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, AzureDataHttp.SearchScope, key, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            return (null, response.StatusCode, ArmHttp.ErrorMessage(text));
        using var doc = JsonDocument.Parse(text);
        return (doc.RootElement.Clone(), response.StatusCode, "");
    }

    /// <summary>A key from Azure Resource Manager; null when your account isn't allowed to read it.</summary>
    private async Task<string?> ReadKeyAsync(SearchServiceInfo service, SearchKeyUse use, CancellationToken cancellationToken)
    {
        try
        {
            var keys = await arm.PostReadAsync($"https://management.azure.com{service.Id}/{(use == SearchKeyUse.AdminKeys ? "listAdminKeys" : "listQueryKeys")}?api-version=2023-11-01", "", cancellationToken);
            var key = use == SearchKeyUse.AdminKeys ? AzureFind.S(keys, "primaryKey") : AzureSearchJson.Items(keys).Select(k => AzureFind.S(k, "key")).FirstOrDefault(k => k.Length > 0);
            return key is { Length: > 0 } ? key : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<TResult>> ForEachAsync<T, TResult>(IReadOnlyList<T> items, Func<T, Task<TResult>> read, CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(Parallel);
        return await Task.WhenAll(items.Select(async item =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await read(item);
            }
            finally
            {
                gate.Release();
            }
        }));
    }
}

/// <summary>Reads AI Search's answers. Pure, so it's unit tested.</summary>
internal static class AzureSearchJson
{
    private const int MaxItems = 5;

    public static IEnumerable<JsonElement> Items(JsonElement root) => List(root, "value");

    public static IndexerStatus Indexer(string name, string targetIndex, JsonElement root)
    {
        var last = root.TryGetProperty("lastResult", out var l) && l.ValueKind == JsonValueKind.Object ? l : default;
        return new IndexerStatus(name, targetIndex)
        {
            Status = AzureFind.S(root, "status"),
            LastResult = Text(last, "status"),
            LastStart = Date(last, "startTime"),
            LastEnd = Date(last, "endTime"),
            ItemsProcessed = Long(last, "itemsProcessed"),
            ItemsFailed = Long(last, "itemsFailed"),
            ErrorMessage = Text(last, "errorMessage") is { Length: > 0 } e ? e : null,
            Errors = List(last, "errors").Take(MaxItems).Select(x => SearchRules.ItemText(Text(x, "key"), Text(x, "errorMessage"), Text(x, "name"), Text(x, "details"))).ToList(),
            WarningCount = List(last, "warnings").Count(),
            Warnings = List(last, "warnings").Take(MaxItems).Select(x => SearchRules.ItemText(Text(x, "key"), Text(x, "message"), Text(x, "name"), Text(x, "details"))).ToList(),
        };
    }

    public static SearchStorage Storage(JsonElement root)
    {
        var storage = root.TryGetProperty("counters", out var c) && c.TryGetProperty("storageSize", out var s) ? s : default;
        return new SearchStorage(Long(storage, "usage"), Long(storage, "quota") is > 0 and var quota ? quota : null);
    }

    public static long Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static string Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object ? AzureFind.S(e, name) : "";

    private static IEnumerable<JsonElement> List(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static DateTimeOffset? Date(JsonElement e, string name) =>
        DateTimeOffset.TryParse(Text(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
