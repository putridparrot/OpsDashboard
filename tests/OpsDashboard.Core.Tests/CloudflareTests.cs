using System.Net;
using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Core.Timeline;
using OpsDashboard.Plugins.Cloudflare;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

/// <summary>Shaped like cloudflarestatus.com's own answers.</summary>
internal static class CloudflareJson
{
    public const string Summary = """
        {
          "status": { "indicator": "minor", "description": "Partially Degraded Service" },
          "components": [
            { "id": "svc", "name": "Cloudflare Sites and Services", "status": "degraded_performance", "group": true, "group_id": null },
            { "id": "workers", "name": "Workers", "status": "degraded_performance", "group": false, "group_id": "svc" },
            { "id": "cni", "name": "Cloud Network Interconnect (CNI)", "status": "operational", "group": false, "group_id": "svc" },
            { "id": "r2", "name": "R2", "status": "major_outage", "group": false, "group_id": "svc" },
            { "id": "eu", "name": "Europe", "status": "partial_outage", "group": true, "group_id": null },
            { "id": "lhr", "name": "London, United Kingdom - (LHR)", "status": "partial_outage", "group": false, "group_id": "eu" },
            { "id": "waw", "name": "Warsaw, Poland - (WAW)", "status": "under_maintenance", "group": false, "group_id": "eu" },
            { "id": "odd", "name": "Berlin", "status": "something_new", "group": false, "group_id": "eu" }
          ],
          "incidents": [
            { "id": "i1", "name": "Workers events missing", "status": "identified", "impact": "minor", "started_at": "2026-10-20T01:00:00Z", "updated_at": "2026-10-21T01:00:00Z",
              "components": [ { "id": "workers", "name": "Workers", "status": "degraded_performance" } ],
              "incident_updates": [
                { "status": "investigating", "body": "Looking.", "display_at": "2026-10-20T01:00:00Z" },
                { "status": "identified", "body": "<p>Found &amp; fixing.</p>Soon.", "display_at": "2026-10-21T01:00:00Z" } ] }
          ],
          "scheduled_maintenances": [
            { "id": "m1", "name": "LHR (London)", "status": "scheduled", "impact": "maintenance", "scheduled_for": "2026-11-02T01:00:00Z", "scheduled_until": "2026-11-02T06:00:00Z",
              "updated_at": "2026-10-30T01:00:00Z", "components": [ { "id": "lhr", "name": "London, United Kingdom - (LHR)", "status": "operational" } ], "incident_updates": [] }
          ]
        }
        """;

    public const string Incidents = """
        { "incidents": [
          { "id": "i1", "name": "Workers events missing", "status": "identified", "impact": "minor", "updated_at": "2026-10-21T01:00:00Z", "components": [] },
          { "id": "i0", "name": "Dashboard down", "status": "resolved", "impact": "critical", "started_at": "2026-10-31T01:00:00Z", "resolved_at": "2026-10-31T02:00:00Z",
            "updated_at": "2026-10-31T02:00:00Z", "components": [ { "id": "cni", "name": "Cloud Network Interconnect (CNI)", "status": "operational" } ] } ] }
        """;

    public const string Maintenance = """{ "scheduled_maintenances": [] }""";

    public static CloudflareStatus Status() => CloudflareStatusRules.Parse(Summary, Incidents, Maintenance, T0);
}

public sealed class CloudflareStatusRulesTests
{
    private static readonly CloudflareStatus Status = CloudflareJson.Status();

    [Fact]
    public void Services_and_data_centres_are_told_apart_by_their_group()
    {
        Assert.Equal(["Cloud Network Interconnect (CNI)", "R2", "Workers"], Status.Services.Select(c => c.Name));
        Assert.Equal(["odd", "lhr", "waw"], Status.DataCentres.Select(c => c.Id));
        Assert.Equal("Europe", Assert.Single(Status.Regions).Name);
        Assert.Equal(ComponentState.Unknown, Status.DataCentres.First().State);
    }

    [Fact]
    public void The_same_incident_in_two_documents_is_listed_once_with_the_details_of_the_summary()
    {
        var i = Assert.Single(Status.Incidents, i => i.Id == "i1");

        Assert.Equal(["Workers"], i.Services);
        Assert.Equal(["identified", "investigating"], i.Updates.Select(u => u.Status));
        Assert.Equal("Found & fixing.\nSoon.", i.Updates[0].Text);
        Assert.Equal("https://www.cloudflarestatus.com/incidents/i1", i.Link);
        Assert.False(Status.Incidents.Single(x => x.Id == "i0").Active);
    }

    [Fact]
    public void By_default_every_service_is_followed_and_no_data_centre()
    {
        var events = CloudflareStatusRules.Events(Status, new CloudflareSettings(), T0.AddDays(-30));

        Assert.Equal(["i0", "i1"], events.Select(e => e.Id).Order());
        Assert.Equal(Severity.Warning, events.Single(e => e.Id == "i1").Severity);
        Assert.Equal(Severity.Critical, events.Single(e => e.Id == "i0").Severity);
    }

    [Theory]
    [InlineData("lhr", true)]
    [InlineData("eu", true)]
    [InlineData("waw", false)]
    public void Maintenance_counts_when_its_data_centre_or_region_is_followed(string followed, bool expected)
    {
        var events = CloudflareStatusRules.Events(Status, new CloudflareSettings { DataCentres = [followed] }, T0);

        Assert.Equal(expected, events.Any(e => e is { Id: "m1", Kind: HealthEventKind.PlannedMaintenance }));
    }

    [Fact]
    public void Choosing_services_leaves_the_others_out_but_not_incidents_that_name_nothing()
    {
        var settings = new CloudflareSettings { AllServices = false, Services = ["r2"] };

        Assert.False(settings.Follows(Status.Incidents.Single(i => i.Id == "i1")));
        Assert.True(settings.Follows(new CloudflareIncident("x", "Something", "investigating", "none", false)));
    }

    [Fact]
    public void Trouble_an_open_incident_explains_is_not_raised_twice_and_maintenance_is_not_trouble()
    {
        Assert.Equal(["r2"], CloudflareStatusRules.Unexplained(Status, new CloudflareSettings()).Select(c => c.Id));
        Assert.Equal(["lhr", "r2"], CloudflareStatusRules.Unexplained(Status, new CloudflareSettings { DataCentres = ["eu"] }).Select(c => c.Id).Order());
    }
}

public sealed class CloudflareHealthTests : IDisposable
{
    private static readonly ExplanationEngine Explanations = new(CommonRules.All);
    private readonly LocalDatabase _db = LocalDatabase.InMemory();
    private readonly ManualTime _time = new(T0);
    private readonly Dictionary<string, Func<HttpResponseMessage>> _answers = new()
    {
        ["summary.json"] = () => Ok(CloudflareJson.Summary),
        ["incidents.json"] = () => Ok(CloudflareJson.Incidents),
        ["scheduled-maintenances.json"] = () => Ok(CloudflareJson.Maintenance),
    };
    private int _calls;

    public void Dispose() => _db.Dispose();

    private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private sealed class Handler(CloudflareHealthTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref test._calls);
            return Task.FromResult(test._answers[request.RequestUri!.Segments[^1]]());
        }
    }

    private CloudflareStatusClient Client() => new(new HttpClient(new Handler(this)), Explanations, _time);

    private ServiceHealthService Health(CloudflareStatusClient client) =>
        new([new CloudflareHealth(client, new SettingsService(new SettingsStore(_db)), _time)], Explanations, _time);

    [Fact]
    public async Task Public_status_is_read_once_whatever_the_environments_and_belongs_to_none()
    {
        var health = Health(Client());

        var none = await health.GetAsync([], CancellationToken.None);
        var two = await health.GetAsync([Env("prod"), Env("test")], CancellationToken.None);

        Assert.Equal(3, _calls);
        Assert.Equal(none.Events.Count, two.Events.Count);
        Assert.All(two.Events, e => Assert.Null(e.EnvironmentName));

        var findings = HealthRules.Findings(two, T0);
        Assert.Equal([(Severity.Warning, "Service issue: Cloudflare: Workers events missing"), (Severity.Error, "Cloudflare R2 is unavailable")], findings.Select(f => (f.Severity, f.Title)));
        Assert.Equal("https://www.cloudflarestatus.com/incidents/i1", Assert.Single(findings[0].Evidence).Url);
    }

    [Fact]
    public async Task An_answer_is_shared_for_a_minute_unless_a_refresh_asks()
    {
        var client = Client();

        await client.GetAsync(CancellationToken.None);
        await client.GetAsync(CancellationToken.None);
        Assert.Equal(3, _calls);
        await client.GetAsync(CancellationToken.None, force: true);
        Assert.Equal(6, _calls);
        _time.Advance(TimeSpan.FromMinutes(2));
        await client.GetAsync(CancellationToken.None);
        Assert.Equal(9, _calls);
    }

    [Fact]
    public async Task Without_the_history_the_open_incidents_still_show_and_the_gap_is_named()
    {
        _answers["incidents.json"] = () => new HttpResponseMessage(HttpStatusCode.BadGateway);

        var status = await Client().GetAsync(CancellationToken.None);

        Assert.Contains(status.Incidents, i => i.Id == "i1");
        Assert.Equal("recent incidents", Assert.Single(status.BlindSpots).What);
    }

    [Fact]
    public async Task A_proxy_page_instead_of_the_status_is_explained()
    {
        _answers["summary.json"] = () => Ok("<html>Sign in to the network</html>");

        var ex = await Assert.ThrowsAsync<ExplainedException>(() => Health(Client()).GetAsync([], CancellationToken.None));

        Assert.Equal("cloudflare.not-json", ex.Explanation.RuleId);
    }

    [Fact]
    public async Task The_timeline_shows_it_once_across_environments_with_cloudflares_own_severity()
    {
        var feed = new ProviderHealthChangeFeed(Health(Client()));

        var events = (await feed.ListChangesAsync(Env("prod"), T0.AddDays(-2), T0, CancellationToken.None)).Value;

        var e = Assert.Single(events);
        Assert.Equal(("Service issue: Cloudflare: Dashboard down", Severity.Critical, "cloudflare/status"), (e.Title, e.Severity, e.Href));
        Assert.True(e.IsTrouble);
        Assert.Single(TimelineRules.Merge([e with { EnvironmentName = "prod" }, e with { EnvironmentName = "test" }]));
    }

    [Fact]
    public void The_plugin_composes()
    {
        var plugins = new PluginCatalog([new LoadedPlugin("cloudflare", "Cloudflare", "", typeof(CloudflarePlugin).Assembly, new CloudflarePlugin(), true)]);
        using var services = new ServiceCollection().AddLogging().AddOpsDashboardCore(_db, plugins).BuildServiceProvider();

        Assert.True(services.GetRequiredService<ServiceHealthService>().HasProviders);
        Assert.Contains(services.GetServices<IMonitorTask>(), t => t is ProviderHealthCheck);
    }
}
