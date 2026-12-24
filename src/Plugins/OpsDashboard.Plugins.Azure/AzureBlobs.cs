using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using OpsDashboard.Core.Data;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Blob storage with your sign-in (Storage Blob Data Reader). Account keys are never read. GETs only.</summary>
public sealed class AzureBlobs(ResourceGraphClient graph, AzureScopeDiscovery discovery, AzureDataHttp http) : IBlobProvider
{
    private const string Version = "2023-11-03";
    private const int NewestPages = 4;

    public string Provider => ProviderNames.Azure;

    public string SourceName => "Azure Blob storage";

    public async Task<ProviderResult<IReadOnlyList<StorageAccountInfo>>> ListAccountsAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var (rows, blindSpots) = await AzureFind.ResourcesAsync(graph, discovery, scopes, SourceName, "microsoft.storage/storageaccounts", "blob = tostring(properties.primaryEndpoints.blob)", cancellationToken);
        var accounts = rows.Select(r => new StorageAccountInfo(ProviderNames.Azure, AzureFind.S(r, "id"), AzureFind.S(r, "name"), AzureFind.S(r, "blob")))
            .Where(a => a.Endpoint.Length > 0) // file-only accounts have none
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ProviderResult<IReadOnlyList<StorageAccountInfo>>(accounts, blindSpots);
    }

    public async Task<IReadOnlyList<string>> ListContainersAsync(StorageAccountInfo account, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        string? marker = null;
        do
        {
            var (page, next) = AzureBlobXml.Containers(await TextAsync(account, $"?comp=list&maxresults=5000{Marker(marker)}", cancellationToken));
            names.AddRange(page);
            marker = next;
        }
        while (marker is not null && names.Count < 20_000);
        return names;
    }

    public async Task<BlobListing> ListAsync(StorageAccountInfo account, string container, string prefix, CancellationToken cancellationToken)
    {
        var (folders, blobs, next) = AzureBlobXml.Listing(await TextAsync(account, $"{ListUrl(container, prefix)}&delimiter=%2F&maxresults=1000", cancellationToken));
        return new BlobListing(folders, blobs, next is not null);
    }

    public async Task<NewestBlob> NewestAsync(StorageAccountInfo account, string container, string prefix, CancellationToken cancellationToken)
    {
        BlobItem? newest = null;
        var looked = 0;
        string? marker = null;
        for (var page = 0; page < NewestPages; page++)
        {
            var (_, blobs, next) = AzureBlobXml.Listing(await TextAsync(account, $"{ListUrl(container, prefix)}&maxresults=5000{Marker(marker)}", cancellationToken));
            looked += blobs.Count;
            newest = blobs.Append(newest).OfType<BlobItem>().MaxBy(b => b.LastModified);
            if ((marker = next) is null)
                return new NewestBlob(newest, looked, true);
        }
        return new NewestBlob(newest, looked, false);
    }

    public async Task<byte[]> ReadStartAsync(StorageAccountInfo account, string container, string name, int maxBytes, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(account, BlobUrl(container, name), new RangeHeaderValue(0, maxBytes - 1), wholeBody: true, cancellationToken);
        return response is null ? [] : await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task DownloadAsync(StorageAccountInfo account, string container, string name, Stream destination, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(account, BlobUrl(container, name), null, wholeBody: false, cancellationToken);
        if (response is not null)
            await response.Content.CopyToAsync(destination, cancellationToken);
    }

    private static string ListUrl(string container, string prefix) => $"{Uri.EscapeDataString(container)}?restype=container&comp=list&prefix={Uri.EscapeDataString(prefix)}";

    private static string Marker(string? marker) => marker is null ? "" : $"&marker={Uri.EscapeDataString(marker)}";

    internal static string BlobUrl(string container, string name) => $"{Uri.EscapeDataString(container)}/{string.Join('/', name.Split('/').Select(Uri.EscapeDataString))}";

    private async Task<string> TextAsync(StorageAccountInfo account, string pathAndQuery, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(account, pathAndQuery, null, wholeBody: true, cancellationToken);
        return await response!.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <returns>Null for a range of an empty file.</returns>
    private async Task<HttpResponseMessage?> SendAsync(StorageAccountInfo account, string pathAndQuery, RangeHeaderValue? range, bool wholeBody, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{account.Endpoint.TrimEnd('/')}/{pathAndQuery}");
        request.Headers.Add("x-ms-version", Version);
        request.Headers.Range = range;
        var response = await http.SendAsync(request, AzureDataHttp.StorageScope, null, cancellationToken, wholeBody);
        if (response.IsSuccessStatusCode)
            return response;
        using (response)
        {
            if (range is not null && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                return null;
            var (code, message) = AzureBlobXml.Error(await response.Content.ReadAsStringAsync(cancellationToken));
            throw AzureDataKnowledge.Failure($"Reading {account.Name}", AzureBlobXml.Describe(account, response.StatusCode, code, message),
                $"az storage container list --account-name {account.Name} --auth-mode login --query \"[].name\"");
        }
    }
}

/// <summary>Reads Blob storage's answers. Pure, so it's unit tested.</summary>
internal static partial class AzureBlobXml
{
    /// <summary>A List Blobs answer: BlobPrefix entries are folders, Blob entries files. Data Lake accounts also list directories as blobs; those are left out.</summary>
    public static (IReadOnlyList<string> Folders, IReadOnlyList<BlobItem> Blobs, string? Next) Listing(string xml)
    {
        var root = Parse(xml);
        var entries = root?.Element("Blobs");
        var folders = Names(entries?.Elements("BlobPrefix"));
        var blobs = (entries?.Elements("Blob") ?? [])
            .Select(b => (Name: (string?)b.Element("Name") ?? "", Properties: b.Element("Properties")))
            .Where(b => (string?)b.Properties?.Element("ResourceType") != "directory")
            .Select(b => new BlobItem(b.Name,
                long.TryParse((string?)b.Properties?.Element("Content-Length"), out var size) ? size : 0,
                DateTimeOffset.TryParse((string?)b.Properties?.Element("Last-Modified"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null,
                (string?)b.Properties?.Element("Content-Type") ?? ""))
            .ToList();
        return (folders, blobs, Next(root));
    }

    public static (IReadOnlyList<string> Names, string? Next) Containers(string xml)
    {
        var root = Parse(xml);
        return (Names(root?.Element("Containers")?.Elements("Container")), Next(root));
    }

    public static (string Code, string Message) Error(string xml)
    {
        string Value(string name) => Regex.Match(xml, $"<{name}>([^<]+)</{name}>").Groups[1].Value;
        return (Value("Code"), Value("Message").Split('\n')[0].Trim());
    }

    /// <summary>A refused request as error text: the account's host, the status, and storage's code and message. No tokens are ever in it.</summary>
    public static string Describe(StorageAccountInfo account, HttpStatusCode status, string code, string message)
    {
        var host = Uri.TryCreate(account.Endpoint, UriKind.Absolute, out var uri) ? uri.Host : account.Endpoint;
        return $"{host} answered HTTP {(int)status} {(code.Length > 0 ? code : status.ToString())}{(message.Length > 0 ? $": {message}" : "")}";
    }

    private static XElement? Parse(string xml) => XDocument.Parse(xml.TrimStart('\uFEFF')).Root;

    private static List<string> Names(IEnumerable<XElement>? elements) =>
        (elements ?? []).Select(e => (string?)e.Element("Name") ?? "").Where(n => n.Length > 0).ToList();

    private static string? Next(XElement? root) => (string?)root?.Element("NextMarker") is { Length: > 0 } next ? next : null;
}
