using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using OpsDashboard.Core.Data;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Snapshots;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Plugins.Azure.Tests;

/// <summary>Answers requests from a function, and remembers them.</summary>
internal sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<(string Url, string? Token, string? Key)> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.Parameter, request.Headers.TryGetValues("api-key", out var keys) ? keys.Single() : null));
        return Task.FromResult(answer(request));
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal sealed class FakeCredential : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext context, CancellationToken cancellationToken) => new($"token for {context.Scopes[0]}", DateTimeOffset.UtcNow.AddHours(1));

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken cancellationToken) => new(GetToken(context, cancellationToken));
}

public class AzureCostTests
{
    private const string Sub = "11111111-1111-1111-1111-111111111111";

    private static string Page(string rows, string next = "") => """
        { "properties": { "nextLink": "NEXT", "columns": [ {"name":"Cost"}, {"name":"UsageDate"}, {"name":"ResourceGroupName"}, {"name":"ServiceName"}, {"name":"Currency"} ], "rows": [ROWS] } }
        """.Replace("NEXT", next).Replace("ROWS", rows);

    private static Task<ProviderResult<IReadOnlyList<CostLine>>> ReadAsync(FakeHttp http, params CloudScope[] scopes) =>
        new AzureCost(new ArmHttp(new FakeCredential(), new HttpClient(http)), null!).ReadAsync(scopes, new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 29), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Reads_every_page_and_keeps_only_the_environments_resource_groups()
    {
        var next = $"https://management.azure.com/subscriptions/{Sub}/page2";
        var http = new FakeHttp(r => FakeHttp.Json(r.RequestUri!.ToString() == next
            ? Page("""[2, 20261002, "RG-App", "Storage", "GBP"]""")
            : Page("""[1.25, 20261001, "rg-app", "SQL Database", "GBP"], [9, 20261001, "rg-other", "SQL Database", "GBP"]""", next)));

        var result = await ReadAsync(http, AzureScopes.ResourceGroup(Sub, "rg-app"));

        Assert.Equal([new CostLine(Sub, "rg-app", "SQL Database", new DateOnly(2026, 10, 1), 1.25m, "GBP"), new CostLine(Sub, "RG-App", "Storage", new DateOnly(2026, 10, 2), 2, "GBP")], result.Value);
        Assert.Empty(result.BlindSpots);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task A_next_page_on_another_host_is_never_asked_for()
    {
        var http = new FakeHttp(_ => FakeHttp.Json(Page("""[1, 20261001, "rg", "SQL", "GBP"]""", "https://evil.example/next")));

        await ReadAsync(http, AzureScopes.Subscription(Sub));

        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Waits_as_asked_when_throttled_then_gives_up_with_a_reason()
    {
        HttpResponseMessage Throttled()
        {
            var response = FakeHttp.Json("""{"error":{"code":"429","message":"Too many requests"}}""", HttpStatusCode.TooManyRequests);
            response.Headers.Add("x-ms-ratelimit-microsoft.costmanagement-qpu-retry-after", "0");
            return response;
        }
        var tries = 0;
        var recovers = await ReadAsync(new FakeHttp(_ => ++tries == 1 ? Throttled() : FakeHttp.Json(Page(""))), AzureScopes.Subscription(Sub));
        var http = new FakeHttp(_ => Throttled());
        var never = await ReadAsync(http, AzureScopes.Subscription(Sub));

        Assert.Empty(recovers.BlindSpots);
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal("Cost throttled", Assert.Single(never.BlindSpots).Reason);
    }

    [Fact]
    public async Task One_refused_subscription_does_not_hide_the_others()
    {
        var other = "22222222-2222-2222-2222-222222222222";
        var http = new FakeHttp(r => r.RequestUri!.ToString().Contains(Sub)
            ? FakeHttp.Json("""{"error":{"code":"RBACAccessDenied","message":"The client does not have authorization to perform action."}}""", HttpStatusCode.Forbidden)
            : FakeHttp.Json(Page("""[1, 20261001, "rg", "SQL", "GBP"]""")));

        var result = await ReadAsync(http, AzureScopes.Subscription(Sub), AzureScopes.Subscription(other));

        Assert.Equal(other, Assert.Single(result.Value).ScopeId);
        var spot = Assert.Single(result.BlindSpots);
        Assert.Equal("No cost access", spot.Reason);
        Assert.StartsWith("az rest --method post", spot.Explanation!.Command);
    }

    [Fact]
    public void Resource_details_are_only_asked_for_when_needed_and_carry_no_secrets()
    {
        CloudScope[] scopes = [AzureScopes.Subscription(Sub)];
        Assert.DoesNotContain("properties", ResourceGraph.BuildQuery(scopes, new ResourceQuery()));
        Assert.Contains("kind, sku, properties", ResourceGraph.BuildQuery(scopes, new ResourceQuery { IncludeDetails = true }));

        var resource = Assert.Single(ResourceGraph.ParseRows("""
            [{ "id": "/x", "name": "x", "type": "t", "kind": "app,linux", "sku": { "name": "P1v3", "tier": "PremiumV3", "capacity": 2 }, "properties": { "httpsOnly": true, "adminPassword": "hunter2" } }]
            """));

        Assert.Equal(("app,linux", "P1v3 / PremiumV3 / 2"), (resource.Kind, resource.Sku));
        Assert.Equal(("True", ResourceProperties.Hidden), (resource.Properties["httpsOnly"], resource.Properties["adminPassword"]));
    }
}

public sealed class AzureSearchTests : IDisposable
{
    private static readonly SearchServiceInfo Service = new("azure", "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Search/searchServices/srch", "srch", "srch.search.windows.net");
    private readonly LocalDatabase _db = LocalDatabase.InMemory();
    private readonly SearchKeyPolicy _policy;
    private readonly FakeHttp _arm = new(r => FakeHttp.Json(r.RequestUri!.AbsolutePath.EndsWith("listAdminKeys") ? """{"primaryKey":"admin-key"}""" : """{"value":[{"name":null,"key":"query-key"}]}"""));

    public AzureSearchTests() => _policy = new SearchKeyPolicy(new DocumentStore(_db));

    public void Dispose() => _db.Dispose();

    private AzureSearch Provider(FakeHttp service)
    {
        var arm = new ArmHttp(new FakeCredential(), new HttpClient(_arm));
        return new AzureSearch(null!, null!, arm, new AzureDataHttp(arm, new HttpClient(service)), _policy);
    }

    /// <summary>A service that only accepts keys.</summary>
    private static FakeHttp KeysOnly(string answer = """{"@odata.count":2,"value":[{"id":"1"}]}""") =>
        new(r => r.Headers.Contains("api-key") ? FakeHttp.Json(answer) : FakeHttp.Json("", HttpStatusCode.Forbidden));

    private static Task<SearchResult> SearchAsync(AzureSearch search) => search.SearchAsync(Service, "docs", SearchRules.Body(new SavedSearchQuery()), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Without_your_say_no_key_is_ever_read()
    {
        var service = KeysOnly();

        var refused = await Assert.ThrowsAsync<ExplainedException>(() => SearchAsync(Provider(service)));

        Assert.Empty(_arm.Requests);
        Assert.All(service.Requests, r => Assert.Null(r.Key));
        Assert.Equal("Search roles", refused.Explanation.Summary);
    }

    [Fact]
    public async Task A_query_key_is_only_used_to_search_documents()
    {
        _policy.Use = SearchKeyUse.QueryKeys;
        var service = KeysOnly();
        var search = Provider(service);

        Assert.Equal(2, (await SearchAsync(search)).Count);
        await SearchAsync(search);
        Assert.EndsWith("/listQueryKeys?api-version=2023-11-01", Assert.Single(_arm.Requests).Url); // read once, then remembered

        await Assert.ThrowsAsync<ExplainedException>(() => search.GetIndexersAsync(Service, TestContext.Current.CancellationToken));
        Assert.Single(_arm.Requests);
        Assert.Null(service.Requests[^1].Key);
    }

    [Fact]
    public async Task An_admin_key_is_tried_only_after_your_sign_in_and_dropped_when_turned_off()
    {
        _policy.Use = SearchKeyUse.AdminKeys;
        var service = KeysOnly("""{"counters":{"storageSize":{"usage":5,"quota":10}}}""");
        var search = Provider(service);

        Assert.Equal(new SearchStorage(5, 10), await search.GetStorageAsync(Service, TestContext.Current.CancellationToken));
        Assert.Equal([null, "admin-key"], service.Requests.Select(r => r.Key));

        _policy.Use = SearchKeyUse.None;
        await Assert.ThrowsAsync<ExplainedException>(() => search.GetStorageAsync(Service, TestContext.Current.CancellationToken));
        Assert.Null(service.Requests[^1].Key);
    }

    [Fact]
    public async Task A_service_that_accepts_your_sign_in_is_never_asked_with_a_key()
    {
        _policy.Use = SearchKeyUse.AdminKeys;
        var service = new FakeHttp(_ => FakeHttp.Json("""{"value":[]}"""));

        await Provider(service).GetIndexersAsync(Service, TestContext.Current.CancellationToken);

        Assert.Empty(_arm.Requests);
        Assert.Equal("token for https://search.azure.com/.default", Assert.Single(service.Requests).Token);
    }

    [Fact]
    public async Task Errors_never_contain_the_key()
    {
        _policy.Use = SearchKeyUse.AdminKeys;
        var service = new FakeHttp(_ => FakeHttp.Json("""{"error":{"code":"","message":"Invalid expression: Syntax error at position 9"}}""", HttpStatusCode.Forbidden));

        var error = await Assert.ThrowsAsync<ExplainedException>(() => SearchAsync(Provider(service)));

        Assert.DoesNotContain("admin-key", JsonSerializer.Serialize(error.Explanation));
    }

    [Theory]
    [InlineData("https://srch.search.windows.net/indexes", true)]
    [InlineData("https://acct.blob.core.windows.net/", true)]
    [InlineData("https://acct.z01.blob.storage.azure.net/", true)]
    [InlineData("http://acct.blob.core.windows.net/", false)]
    [InlineData("https://acct.blob.core.windows.net.evil.example/", false)]
    [InlineData("https://acct.blob.core.windows.net:8443/", false)]
    [InlineData("https://acct.blob.core.windows.net@evil.example/", false)]
    public void Tokens_only_go_to_search_and_storage_hosts(string url, bool expected) => Assert.Equal(expected, AzureDataHttp.IsServiceHost(new Uri(url)));

    [Fact]
    public void Reads_an_indexers_status()
    {
        var status = AzureSearchJson.Indexer("ix", "docs", JsonDocument.Parse("""
            { "status": "running", "lastResult": { "status": "transientFailure", "startTime": "2026-10-29T06:00:00Z", "endTime": "2026-10-29T06:01:00Z", "itemsProcessed": 9, "itemsFailed": 2,
              "errorMessage": "Too many errors", "errors": [ { "key": "a.pdf", "errorMessage": "Could not parse document", "name": "DocumentExtraction", "details": null } ],
              "warnings": [ { "key": "b.pdf", "message": "Truncated" } ] } }
            """).RootElement);

        Assert.Equal(("transientFailure", 9L, 2L, "Too many errors", 1), (status.LastResult, status.ItemsProcessed, status.ItemsFailed, status.ErrorMessage, status.WarningCount));
        Assert.Equal("a.pdf: Could not parse document [DocumentExtraction]", Assert.Single(status.Errors));
        Assert.Equal("", AzureSearchJson.Indexer("new", "docs", JsonDocument.Parse("""{ "status": "running", "lastResult": null }""").RootElement).LastResult);
    }
}

public class AzureBlobTests
{
    private static readonly StorageAccountInfo Account = new("azure", "/x/stdata", "stdata", "https://stdata.blob.core.windows.net/");

    private static AzureBlobs Provider(FakeHttp http)
    {
        var arm = new ArmHttp(new FakeCredential(), new HttpClient(new FakeHttp(_ => throw new InvalidOperationException())));
        return new AzureBlobs(null!, null!, new AzureDataHttp(arm, new HttpClient(http)));
    }

    private static HttpResponseMessage Xml(string xml, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };

    private static string List(string entries, string next = "") => $"\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?><EnumerationResults><Blobs>{entries}</Blobs><NextMarker>{next}</NextMarker></EnumerationResults>";

    private static string Blob(string name, string modified, string extra = "") =>
        $"<Blob><Name>{name}</Name><Properties><Last-Modified>{modified}</Last-Modified><Content-Length>2048</Content-Length><Content-Type>text/csv</Content-Type>{extra}</Properties></Blob>";

    [Fact]
    public void Parses_folders_and_files_and_leaves_out_data_lake_directories()
    {
        var (folders, blobs, next) = AzureBlobXml.Listing(List("<BlobPrefix><Name>daily/2026/</Name></BlobPrefix>" + Blob("daily/orders.csv", "Thu, 29 Oct 2026 06:00:00 GMT")
            + Blob("daily/2026", "Thu, 29 Oct 2026 07:00:00 GMT", "<ResourceType>directory</ResourceType>"), "abc"));

        Assert.Equal(["daily/2026/"], folders);
        Assert.Equal(new BlobItem("daily/orders.csv", 2048, new DateTimeOffset(2026, 10, 29, 6, 0, 0, TimeSpan.Zero), "text/csv"), Assert.Single(blobs));
        Assert.Equal("orders.csv", blobs[0].FileName);
        Assert.Equal("abc", next);
    }

    [Fact]
    public async Task The_newest_file_is_looked_for_across_pages_up_to_a_limit()
    {
        var http = new FakeHttp(r => r.RequestUri!.Query.Contains("marker=2") ? Xml(List(Blob("a/new.csv", "Thu, 29 Oct 2026 06:00:00 GMT"))) : Xml(List(Blob("a/old.csv", "Wed, 28 Oct 2026 06:00:00 GMT"), "2")));
        var newest = await Provider(http).NewestAsync(Account, "in", "a/", TestContext.Current.CancellationToken);
        Assert.Equal(("a/new.csv", 2, true), (newest.Item!.Name, newest.Looked, newest.Complete));

        var endless = new FakeHttp(_ => Xml(List(Blob("a/old.csv", "Wed, 28 Oct 2026 06:00:00 GMT"), "more")));
        Assert.False((await Provider(endless).NewestAsync(Account, "in", "a/", TestContext.Current.CancellationToken)).Complete);
        Assert.Equal(4, endless.Requests.Count);
    }

    [Fact]
    public async Task A_preview_of_an_empty_file_is_empty()
    {
        var http = new FakeHttp(_ => Xml("<Error><Code>InvalidRange</Code></Error>", HttpStatusCode.RequestedRangeNotSatisfiable));

        Assert.Empty(await Provider(http).ReadStartAsync(Account, "in", "a b/ü#.txt", 100, TestContext.Current.CancellationToken));
        Assert.Equal("in/a%20b/%C3%BC%23.txt", AzureBlobs.BlobUrl("in", "a b/ü#.txt"));
    }

    [Fact]
    public async Task A_missing_data_role_is_named()
    {
        var http = new FakeHttp(_ => Xml("<Error><Code>AuthorizationPermissionMismatch</Code><Message>This request is not authorized to perform this operation using this permission.\nRequestId:1</Message></Error>", HttpStatusCode.Forbidden));

        var why = (await Assert.ThrowsAsync<ExplainedException>(() => Provider(http).ListContainersAsync(Account, TestContext.Current.CancellationToken))).Explanation;

        Assert.Equal("Data role missing", why.Summary);
        Assert.Contains("Storage Blob Data Reader", why.LikelyCause);
        Assert.Equal("stdata", Assert.Single(why.Diagnosis!.Dependencies).ResourceName);
        Assert.DoesNotContain("RequestId", JsonSerializer.Serialize(why));
    }
}

public class AzureDataKnowledgeTests
{
    private const string Host = "\nSearch service: srch-dev.search.windows.net";

    private static IEnumerable<string> Codes(string text) => AzureDataKnowledge.Recognise(text).Select(k => k.Code);

    [Theory]
    [InlineData("Document is '42345678' bytes, which exceeds the maximum size '16777216' bytes for document extraction for your current service tier.", "Document too large")]
    [InlineData("Could not parse document. Could not extract text from the PDF: it is password protected.", "Could not parse document")]
    [InlineData("Credentials provided in the connection string are invalid or have expired.", "Data source refused or unreachable")]
    [InlineData("Could not execute skill because the Web Api request failed.", "Skillset error")]
    [InlineData("Request rate is large. Please retry after some time.", "Throttled or over a limit")]
    [InlineData("400 Invalid expression: Syntax error at position 9 in 'status = active'.", "Filter syntax")]
    [InlineData("It refused your sign-in.", "Search roles")]
    public void Common_search_errors_are_recognised(string text, string code)
    {
        Assert.Contains(code, Codes(text + Host));
        Assert.Empty(Codes(text)); // the same words from something else mean something else
    }

    [Fact]
    public void Type_mismatches_and_unknown_fields_name_the_field()
    {
        var mismatch = AzureDataKnowledge.Recognise("The data field 'publishedOn' in the document with key 'abc' has an invalid value of type 'Edm.String' ('yesterday' is not a valid Edm.DateTimeOffset)." + Host);
        Assert.Contains("'publishedOn'", Assert.Single(mismatch, k => k.Code == "Field mapping or type").Meaning);
        var unknown = AzureDataKnowledge.Recognise("Invalid expression: Could not find a property named 'Status' on type 'search.document'." + Host);
        Assert.Contains("'Status'", Assert.Single(unknown, k => k.Code == "Unknown field").Meaning);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "AuthorizationFailure", "Firewall or network rule")]
    [InlineData(HttpStatusCode.NotFound, "ContainerNotFound", "Container not found")]
    [InlineData(HttpStatusCode.NotFound, "BlobNotFound", "File gone")]
    public void Storage_refusals_are_explained(HttpStatusCode status, string code, string expected) =>
        Assert.Equal([expected], Codes(AzureBlobXml.Describe(new StorageAccountInfo("azure", "", "stdata", "https://stdata.blob.core.windows.net/"), status, code, "")));

    [Theory]
    [InlineData("HTTP 422: Cost Management supports only Enterprise Agreement (SubscriptionTypeNotSupported)", "Offer not supported")]
    [InlineData("HTTP 401: x (IndirectCostDisabled)", "Charges hidden")]
    public void Cost_refusals_are_explained(string text, string code) => Assert.Equal(code, Codes($"Cost Management answered {text}").First());

    [Fact]
    public void A_late_watched_folder_asks_whether_the_writer_stopped()
    {
        var now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
        var watch = new BlobWatch { Name = "imports", Account = "stdata", Container = "in", Prefix = "daily/", MaxAgeHours = 24 };
        var problem = BlobRules.Evaluate(new BlobWatchResult(watch, new NewestBlob(new BlobItem("daily/a.csv", 10, now.AddHours(-30), "text/csv"), 1, true)), now)!.Value;
        var empty = BlobRules.Evaluate(new BlobWatchResult(watch, new NewestBlob(null, 0, true)), now)!.Value;

        Assert.Equal(["Writer stopped?"], Codes(problem.Detail));
        Assert.Equal(["Folder empty"], Codes(empty.Detail));
    }
}
