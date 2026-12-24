using System.IO.Compression;
using System.Net;
using System.Text;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Aws;
using OpsDashboard.Plugins.Gcp;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

/// <summary>Shaped like the clouds' own answers. T0 is 1793523600 in Unix time.</summary>
internal static class PublicStatusJson
{
    public const string AwsCurrent = """
        [
          { "date": "1793509200", "arn": "arn:aws:health:me-central-1::event/MULTIPLE_SERVICES/X/A1", "region_name": "UAE", "status": "3", "service": "multipleservices-me-central-1",
            "service_name": "Multiple services", "summary": "Region Availability",
            "event_log": [ { "summary": "Increased Error Rates", "message": "We are investigating.", "status": 1, "timestamp": 1793509200 },
                           { "summary": "Increased Error Rates", "message": "Power is out.", "status": 3, "timestamp": 1793512800 } ],
            "impacted_services": { "ec2-me-central-1": { "current": "3", "max": "3", "service_name": "Amazon EC2" }, "s3-me-central-1": { "current": "0", "max": "3", "service_name": "Amazon S3" } } },
          { "date": "1793509200", "arn": "arn:aws:health:global::event/IAM/X/A2", "status": "2", "service": "iam", "service_name": "AWS IAM", "summary": "[RESOLVED] Sign-in delays",
            "event_log": [ { "summary": "[RESOLVED] Sign-in delays", "message": "Fixed.", "status": 0, "timestamp": 1793516400 } ] }
        ]
        """;

    public const string AwsHistory = """
        { "ec2-us-east-1": [ { "date": "1793350800", "arn": "arn:aws:health:us-east-1::event/EC2/X/H1", "status": "1", "summary": "[RESOLVED] Launch failures",
              "event_log": [ { "summary": "Launch failures", "message": "Looking.", "status": 2, "timestamp": 1793350800 }, { "summary": "[RESOLVED] Launch failures", "message": "Done.", "status": 0, "timestamp": 1793354400 } ] } ],
          "multipleservices-me-central-1": [ { "date": "1793509200", "arn": "arn:aws:health:me-central-1::event/MULTIPLE_SERVICES/X/A1", "status": "3", "summary": "Region Availability", "event_log": [] } ] }
        """;

    public const string AwsServices = """
        [ { "service": "ec2-us-east-1", "service_name": "Amazon EC2", "region_id": "us-east-1", "region_name": "N. Virginia" },
          { "service": "iam", "service_name": "AWS IAM", "region_id": "", "region_name": "" },
          { "service": "ec2-eu-west-2", "service_name": "Amazon EC2", "region_id": "eu-west-2", "region_name": "London" } ]
        """;

    public const string GcpIncidents = """
        [
          { "id": "g1", "begin": "2026-11-01T07:00:00+00:00", "modified": "2026-11-01T08:00:00+00:00", "external_desc": "Storage errors\n in London", "status_impact": "SERVICE_DISRUPTION", "severity": "medium",
            "uri": "incidents/g1", "affected_products": [ { "title": "Google Cloud Storage", "id": "p1" } ],
            "currently_affected_locations": [ { "title": "London (europe-west2)", "id": "europe-west2" } ], "previously_affected_locations": [ { "title": "Iowa (us-central1)", "id": "us-central1" } ],
            "updates": [ { "when": "2026-11-01T07:10:00+00:00", "text": "# Summary\nStarted **now**." } ] },
          { "id": "g2", "begin": "2026-10-20T06:00:00+00:00", "end": "2026-10-20T12:00:00+00:00", "modified": "2026-10-21T06:00:00+00:00", "external_desc": "Network down", "status_impact": "SERVICE_OUTAGE",
            "severity": "high", "uri": "incidents/g2", "affected_products": [], "currently_affected_locations": [], "previously_affected_locations": [ { "title": "Global", "id": "global" }, { "title": "Oregon (us-west1)", "id": "us-west1" } ], "updates": [] }
        ]
        """;

    public const string GcpProducts = """{ "products": [ { "title": "Pub/Sub", "id": "p2" }, { "title": "Google Cloud Storage", "id": "p1" } ] }""";

    public const string GcpRanges = """{ "prefixes": [ { "scope": "europe-west2" }, { "scope": "europe-west2" }, { "scope": "asia-east1" }, { "scope": "global" } ] }""";
}

public sealed class AwsStatusRulesTests
{
    private static readonly PublicStatus Status = AwsStatusRules.Parse(PublicStatusJson.AwsCurrent, PublicStatusJson.AwsHistory, PublicStatusJson.AwsServices);

    private static PublicEvent Event(string id) => Status.Events.Single(e => e.Id.EndsWith(id));

    [Fact]
    public void An_open_event_has_its_region_severity_and_the_services_still_affected()
    {
        var e = Event("A1");

        Assert.True(e.Active);
        Assert.Equal(("Region Availability, UAE (me-central-1)", Severity.Error), (e.Title, e.Severity));
        Assert.Equal(["Amazon EC2"], e.Services);
        Assert.Null(e.End);
        Assert.Equal(["Increased Error Rates\nPower is out.", "Increased Error Rates\nWe are investigating."], e.Updates.Select(u => u.Text));
        Assert.Equal(3, Status.Events.Count); // it's in the history too, but listed once
    }

    [Fact]
    public void A_resolved_event_still_on_the_current_list_is_over_and_a_global_one_has_no_place_in_its_title()
    {
        var e = Event("A2");

        Assert.False(e.Active);
        Assert.Equal(("Sign-in delays", T0.AddHours(-2), Severity.Warning), (e.Title, e.End, e.Severity));
        Assert.True(new PublicStatusSettings().Follows(e));
    }

    [Fact]
    public void A_past_event_is_named_from_the_service_list_and_graded_by_its_worst_moment()
    {
        var e = Event("H1");

        Assert.Equal(("Launch failures, N. Virginia (us-east-1)", Severity.Warning, false), (e.Title, e.Severity, e.Active));
        Assert.Equal(["Amazon EC2"], e.Services);
        Assert.Equal(["eu-west-2", "me-central-1", "us-east-1"], Status.Regions.Select(r => r.Id));
        Assert.Equal(["Amazon EC2", "AWS IAM"], Status.Services);
    }

    [Fact]
    public void What_aws_calls_informational_is_still_a_warning()
    {
        var e = AwsStatusRules.Parse("""[ { "arn": "arn:aws:health:us-east-1::event/EC2/X/B1", "status": "1", "service": "ec2-us-east-1", "service_name": "Amazon EC2", "summary": "Increased error rates", "event_log": [] } ]""", null, null).Events.Single();

        Assert.Equal((true, Severity.Warning, "informational"), (e.Active, e.Severity, e.Impact));
    }

    [Fact]
    public void Open_events_are_read_without_the_other_files()
    {
        var status = AwsStatusRules.Parse(PublicStatusJson.AwsCurrent, null, null);

        Assert.Equal(2, status.Events.Count);
        Assert.Equal("UAE (me-central-1)", Assert.Single(status.Regions).Label);
    }
}

public sealed class GcpStatusRulesTests
{
    private static readonly PublicStatus Status = GcpStatusRules.Parse(PublicStatusJson.GcpIncidents, PublicStatusJson.GcpProducts, PublicStatusJson.GcpRanges);

    [Fact]
    public void An_open_incident_has_where_it_is_now_and_plain_text_updates()
    {
        var e = Status.Events.Single(e => e.Active);

        Assert.Equal(("Storage errors in London", Severity.Warning, "service disruption"), (e.Title, e.Severity, e.Impact));
        Assert.Equal(["London (europe-west2)"], e.Regions.Select(r => r.Label));
        Assert.Equal("Summary\nStarted now.", Assert.Single(e.Updates).Text);
        Assert.Equal("https://status.cloud.google.com/incidents/g1", e.Link);
    }

    [Fact]
    public void A_resolved_incident_keeps_where_it_was_and_a_global_one_is_followed_by_everyone()
    {
        var e = Status.Events.Single(e => !e.Active);

        Assert.Equal((Severity.Error, 2), (e.Severity, e.Regions.Count));
        Assert.True(new PublicStatusSettings().Follows(e));
    }

    [Fact]
    public void Regions_and_products_to_choose_from_are_complete_and_listed_once()
    {
        Assert.Equal(["asia-east1", "London (europe-west2)", "Oregon (us-west1)"], Status.Regions.Select(r => r.Label));
        Assert.Equal(["Google Cloud Storage", "Pub/Sub"], Status.Services);
    }
}

public sealed class PublicStatusSourceTests : IDisposable
{
    private static readonly ExplanationEngine Explanations = new(CommonRules.All);
    private readonly LocalDatabase _db = LocalDatabase.InMemory();
    private readonly ManualTime _time = new(T0);
    private readonly SettingsService _settings;
    private readonly List<string> _asked = [];
    private readonly Dictionary<string, Func<HttpResponseMessage>> _answers = new()
    {
        // As AWS sends them: UTF-16 big-endian with a mark, and gzip.
        ["currentevents"] = () => Ok([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(PublicStatusJson.AwsCurrent)]),
        ["historyevents.json"] = () => Ok(Gzip(PublicStatusJson.AwsHistory)),
        ["services.json"] = () => Ok(Encoding.UTF8.GetBytes(PublicStatusJson.AwsServices)),
    };

    public PublicStatusSourceTests() => _settings = new SettingsService(new SettingsStore(_db));

    public void Dispose() => _db.Dispose();

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static byte[] Gzip(string text)
    {
        using var to = new MemoryStream();
        using (var zip = new GZipStream(to, CompressionMode.Compress))
            zip.Write(Encoding.UTF8.GetBytes(text));
        return to.ToArray();
    }

    private sealed class Handler(PublicStatusSourceTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var file = request.RequestUri!.Segments[^1];
            lock (test._asked)
                test._asked.Add(file);
            return Task.FromResult(test._answers[file]());
        }
    }

    private AwsStatus Aws() => new(new HttpClient(new Handler(this)), Explanations, _settings, _time);

    private Task<HealthOverview> Health(AwsStatus aws) => new ServiceHealthService([aws], Explanations, _time).GetAsync([], CancellationToken.None);

    [Fact]
    public async Task Nothing_in_a_region_is_raised_until_the_region_is_followed()
    {
        var aws = Aws();
        Assert.Empty(HealthRules.Findings(await Health(aws), T0));

        _settings.UpdatePlugin<PublicStatusSettings>("aws", s => s.Regions.Add("me-central-1"));
        var finding = Assert.Single(HealthRules.Findings(await Health(aws), T0));

        Assert.Equal((Severity.Error, "Service issue: AWS: Region Availability, UAE (me-central-1)"), (finding.Severity, finding.Title));
        Assert.Null(finding.EnvironmentName);

        _settings.UpdatePlugin<PublicStatusSettings>("aws", s => (s.AllServices, s.Services) = (false, ["Amazon S3"])); // recovered there
        Assert.Empty(HealthRules.Findings(await Health(aws), T0));
    }

    [Fact]
    public async Task Events_are_read_again_after_a_minute_but_the_list_of_services_once_a_day()
    {
        var aws = Aws();
        await aws.GetAsync(CancellationToken.None);
        await aws.GetAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(2));
        await aws.GetAsync(CancellationToken.None);

        Assert.Equal((2, 1), (_asked.Count(a => a == "currentevents"), _asked.Count(a => a == "services.json")));

        _time.Advance(TimeSpan.FromHours(25));
        await aws.GetAsync(CancellationToken.None);
        Assert.Equal(2, _asked.Count(a => a == "services.json"));
    }

    [Fact]
    public async Task A_file_that_moved_is_a_blind_spot_that_doesnt_blame_your_permissions()
    {
        _answers["historyevents.json"] = () => new HttpResponseMessage(HttpStatusCode.Forbidden);

        var status = await Aws().GetAsync(CancellationToken.None);

        Assert.Equal(2, status.Events.Count);
        var gap = Assert.Single(status.BlindSpots);
        Assert.Equal(("past events", "status.moved"), (gap.What, gap.Explanation!.RuleId));
    }

    [Fact]
    public async Task Without_the_open_events_the_read_fails_rather_than_showing_all_clear()
    {
        _answers["currentevents"] = () => Ok(Encoding.UTF8.GetBytes("<html>Sign in</html>"));

        var ex = await Assert.ThrowsAsync<ExplainedException>(() => Aws().GetAsync(CancellationToken.None));

        Assert.Equal("status.not-json", ex.Explanation.RuleId);
    }
}
