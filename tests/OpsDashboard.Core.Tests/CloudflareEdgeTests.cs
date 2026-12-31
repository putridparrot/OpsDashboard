using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Cloudflare;

namespace OpsDashboard.Core.Tests;

public sealed class CloudflareEdgeTests : IDisposable
{
    private const string Ray = "8f2c1a2b3c4d5e6f-LHR";
    private const string BrandedPage = """<title>shop.example | 502: Bad gateway</title><div id="cf-wrapper"><div id="cf-error-details">Bad gateway</div></div>""";
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    private static EdgeAnswer? Read(int status, string body = "", params (string Name, string Value)[] headers) =>
        new CloudflareEdge().Read(status, headers.Append(("CF-RAY", Ray)).ToDictionary(h => h.Item1, h => h.Item2, StringComparer.OrdinalIgnoreCase), body);

    [Theory]
    [InlineData(520)]
    [InlineData(522)]
    [InlineData(526)]
    [InlineData(530)]
    public void The_52x_codes_mean_the_server_behind_cloudflare_failed(int status) =>
        Assert.Equal(AnsweredBy.EdgeOriginFailed, Read(status, $"error code: {status}", ("cf-cache-status", "DYNAMIC"))!.By);

    [Theory]
    [InlineData(530, "error code: 1033", AnsweredBy.EdgeOriginFailed, "couldn't reach")]
    [InlineData(403, "error code: 1020", AnsweredBy.Edge, "stopped the request")]
    [InlineData(429, "error code: 1015", AnsweredBy.Edge, "stopped the request")]
    [InlineData(500, "error code: 1101", AnsweredBy.Edge, "Worker")]
    [InlineData(403, "<div id=\"cf-error-details\"><h1><span>Error</span> <span class=\"cf-error-code\">1009</span></h1></div>", AnsweredBy.Edge, "1009")]
    public void Its_own_error_codes_say_more_than_the_status(int status, string body, AnsweredBy by, string meaning)
    {
        var answer = Read(status, body)!;

        Assert.Equal(by, answer.By);
        Assert.Contains(meaning, answer.Meaning);
    }

    [Fact]
    public void A_branded_502_is_the_servers_and_a_bare_one_is_cloudflares()
    {
        Assert.Equal(AnsweredBy.Origin, Read(502, BrandedPage)!.By);
        Assert.Equal(AnsweredBy.Edge, Read(504, "")!.By);
        Assert.Equal(AnsweredBy.Edge, Read(502, "<html><center><h1>502 Bad Gateway</h1></center><hr><center>cloudflare</center></html>")!.By);
        Assert.Equal(AnsweredBy.Unclear, Read(502, "error code: 502")!.By);
        Assert.Equal(AnsweredBy.Origin, Read(502, "nginx: bad gateway", ("cf-cache-status", "DYNAMIC"))!.By);
    }

    [Theory]
    [InlineData("HIT", AnsweredBy.EdgeCache)]
    [InlineData("STALE", AnsweredBy.EdgeCache)]
    [InlineData("DYNAMIC", AnsweredBy.Origin)]
    [InlineData("MISS", AnsweredBy.Origin)]
    [InlineData("REVALIDATED", AnsweredBy.Origin)]
    [InlineData("NONE/UNKNOWN", AnsweredBy.Edge)]
    [InlineData("", AnsweredBy.Unclear)]
    public void The_cache_status_says_whether_the_server_was_asked(string cache, AnsweredBy by) =>
        Assert.Equal(by, Read(200, "ok", ("cf-cache-status", cache))!.By);

    [Fact]
    public void Challenges_and_sign_in_pages_never_reached_the_server()
    {
        Assert.Contains("bots", Read(403, "", ("cf-mitigated", "challenge"))!.Meaning);
        Assert.Contains("Cloudflare Access", Read(302, "", ("Location", "https://shop.cloudflareaccess.com/cdn-cgi/access/login"))!.Meaning);
        Assert.Equal(AnsweredBy.Origin, Read(302, "", ("Location", "https://shop.example/login?next=x.cloudflareaccess.com"), ("cf-cache-status", "DYNAMIC"))!.By);
    }

    [Fact]
    public void Text_in_the_servers_own_answer_is_not_mistaken_for_cloudflares() =>
        Assert.Equal(AnsweredBy.Origin, Read(503, """{"status":"Unhealthy","payments":"error code: 1020"}""", ("cf-cache-status", "DYNAMIC"))!.By);

    [Fact]
    public void Without_a_ray_id_it_did_not_come_through_cloudflare() =>
        Assert.Null(new CloudflareEdge().Read(522, new Dictionary<string, string> { ["Server"] = "nginx" }, ""));

    [Fact]
    public void The_finding_says_who_answered_and_keeps_the_error_reading_intact()
    {
        var result = new HealthCheckResult("orders", "prod", "https://orders.example.com/health", HealthState.Unhealthy, default)
        {
            StatusCode = 503, Detail = "503: Unhealthy", Streak = 2, Edge = Read(503, "Unhealthy", ("cf-cache-status", "DYNAMIC")),
        };

        var detail = HealthCheckRules.Finding(result)!.Detail;
        var known = ErrorInsights.Diagnose(detail, [new CloudflareErrorKnowledge()]);

        Assert.Contains($"Your server gave this answer; Cloudflare only passed it on. (Ray ID {Ray})", detail);
        Assert.Empty(known.Known);
        Assert.Equal(FailureKind.Unknown, known.Kind);
        Assert.DoesNotContain("Ray ID", HealthCheckRules.Finding(result with { Edge = null })!.Detail);
    }

    [Fact]
    public async Task A_health_check_reads_it_from_the_answer_and_remembers_it()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
            var stream = client.GetStream();
            await stream.ReadAtLeastAsync(new byte[4096], 1, cancellationToken: TestContext.Current.CancellationToken);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 522 \r\nServer: cloudflare\r\nCF-RAY: {Ray}\r\nContent-Length: 15\r\nConnection: close\r\n\r\nerror code: 522"), TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);
        var catalog = new ServiceCatalogService(new SettingsService(new SettingsStore(_db)));
        catalog.Save(new ServiceInfo { Name = "orders", HealthChecks = [new("prod", $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/health")] });
        var checks = new HttpHealthCheckService(catalog, new DocumentStore(_db), TimeProvider.System, [new CloudflareEdge()]);

        await checks.CheckAsync(null, TestContext.Current.CancellationToken);
        await server;

        var kept = Assert.Single(checks.Latest());
        Assert.Equal((522, AnsweredBy.EdgeOriginFailed, $"Ray ID {Ray}"), (kept.StatusCode, kept.Edge!.By, kept.Edge.RequestId));
    }

    [Fact]
    public void The_plugin_registers_it()
    {
        var services = new ServiceCollection();
        new CloudflarePlugin().ConfigureServices(services);

        Assert.Contains(services, s => s.ServiceType == typeof(IEdgeDetector) && s.ImplementationType == typeof(CloudflareEdge));
    }
}
