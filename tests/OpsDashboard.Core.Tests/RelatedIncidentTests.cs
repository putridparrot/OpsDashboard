using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Plugins.Aws;
using OpsDashboard.Plugins.Cloudflare;
using OpsDashboard.Plugins.Gcp;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

/// <summary>Which open incidents are shown with an error. Mostly about what must not match: a wrong link blames the provider for your own bug.</summary>
public sealed class RelatedIncidentTests
{
    private const string S3 = "Amazon Simple Storage Service";
    private const string S3InLondon = "Connection timed out (exports.s3.eu-west-2.amazonaws.com:443)";
    private const string S3Somewhere = "Connection timed out (exports.s3.amazonaws.com:443)";

    private static readonly IReadOnlyList<IErrorKnowledge> All = [new AwsErrorKnowledge(), new GcpErrorKnowledge(), new CloudflareErrorKnowledge()];

    private static KnownEvent Incident(string service = S3, string? region = "London (eu-west-2)", string provider = "aws", bool followed = false) =>
        new(new HealthEvent(provider, "i1", HealthEventKind.ServiceIssue, "Increased error rates", true, "status")
        {
            Services = [service, "Something else"], Regions = region is null ? [] : [region], Start = T0,
        }, followed, T0);

    private static IReadOnlyList<RelatedIncident> Related(string text, KnownEvent known, DateTimeOffset? at = null) =>
        IncidentRules.Related(ErrorInsights.Diagnose(text, All), [known], errorAt: at);

    [Fact]
    public void The_same_service_in_the_same_region_matches_even_when_not_followed()
    {
        var found = Assert.Single(Related(S3InLondon, Incident()));

        Assert.Equal([S3], found.Services);
        Assert.False(found.CheckRegion);
    }

    [Theory]
    [InlineData("Amazon Simple Queue Service", "London (eu-west-2)", "aws")]
    [InlineData("Amazon S3 Replication Time Control", "London (eu-west-2)", "aws")]
    [InlineData(S3, "Ireland (eu-west-1)", "aws")]
    [InlineData(S3, "London (eu-west-2)", "gcp")]
    public void Another_service_region_or_provider_does_not(string service, string region, string provider) =>
        Assert.Empty(Related(S3InLondon, Incident(service, region, provider, followed: true)));

    [Fact]
    public void Only_open_service_issues_match()
    {
        var known = Incident();
        Assert.Empty(Related(S3InLondon, known with { Event = known.Event with { Active = false } }));
        Assert.Empty(Related(S3InLondon, known with { Event = known.Event with { Kind = HealthEventKind.PlannedMaintenance } }));
        Assert.Empty(Related(S3InLondon, known with { Event = known.Event with { Services = [] } }));
    }

    [Fact]
    public void Without_a_region_in_the_error_only_followed_incidents_match_and_say_to_check_the_region()
    {
        Assert.Empty(Related(S3Somewhere, Incident()));
        Assert.True(Assert.Single(Related(S3Somewhere, Incident(followed: true))).CheckRegion);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Global")]
    [InlineData("global")]
    public void An_incident_everywhere_matches_any_region(string? region)
    {
        Assert.False(Assert.Single(Related(S3InLondon, Incident(region: region))).CheckRegion);
        Assert.False(Assert.Single(Related(S3Somewhere, Incident(region: region))).CheckRegion);
    }

    [Theory]
    [InlineData("An error occurred (AccessDenied): Access Denied, https://exports.s3.eu-west-2.amazonaws.com/x")]
    [InlineData("Amazon.S3.AmazonS3Exception: NoSuchBucket at https://exports.s3.eu-west-2.amazonaws.com/x")]
    public void A_service_that_answered_no_is_not_having_an_outage(string text) => Assert.Empty(Related(text, Incident(followed: true)));

    [Theory]
    [InlineData("Amazon.S3.AmazonS3Exception: Service Unavailable")]
    [InlineData("System.Exception: Export failed\n ---> Amazon.S3.AmazonS3Exception: We encountered an internal error. Please try again.")]
    [InlineData("AmazonS3Exception: The operation has timed out")]
    [InlineData("com.amazonaws.services.s3.model.AmazonS3Exception: Slow (Service: Amazon S3; Status Code: 503; Error Code: 503)")]
    [InlineData("software.amazon.awssdk.services.s3.model.S3Exception: null (Service: S3, Status Code: 500, Request ID: X)")]
    public void An_aws_exception_type_names_the_service_when_no_host_does(string text)
    {
        Assert.True(Assert.Single(Related(text, Incident(followed: true))).CheckRegion);
        Assert.Empty(Related(text, Incident())); // no region to go by, and not one you follow
        Assert.Empty(Related(text, Incident("Amazon Simple Queue Service", followed: true)));
    }

    [Theory]
    [InlineData("Amazon.S3.AmazonS3Exception: The specified bucket is not valid.")]
    [InlineData("Amazon.S3.Model.NoSuchBucketException: Service Unavailable")]
    [InlineData("Amazon.S3.AmazonS3Exception: Access Denied, AccessDenied")]
    [InlineData("Amazon.Runtime.AmazonServiceException: Service Unavailable")]
    [InlineData("Shop.AmazonS3ExportFailed: Service Unavailable")]
    public void An_exception_type_alone_or_with_a_refusal_matches_nothing(string text) => Assert.Empty(Related(text, Incident(followed: true)));

    [Fact]
    public void A_host_wins_over_the_exception_type_because_it_gives_the_region()
    {
        const string text = "Amazon.S3.AmazonS3Exception: Service Unavailable (https://exports.s3.eu-west-1.amazonaws.com/x)";

        Assert.Empty(ErrorInsights.Diagnose(text, All).Services);
        Assert.Empty(Related(text, Incident(followed: true))); // that incident is in eu-west-2
    }

    [Theory]
    [InlineData("Amazon.SimpleNotificationService.AmazonSimpleNotificationServiceException", "Amazon SNS")]
    [InlineData("Amazon.DynamoDBv2.Model.InternalServerErrorException", "DynamoDB")]
    [InlineData("Amazon.CloudWatchLogs.AmazonCloudWatchLogsException", "CloudWatch Logs")]
    [InlineData("AmazonSecurityTokenServiceException", "AWS STS (sign-in)")]
    [InlineData("AWSLambdaException", "Lambda")]
    [InlineData("software.amazon.awssdk.services.ssm.model.SsmException", "Systems Manager (Parameter Store)")]
    public void Exception_types_are_known_by_service(string type, string service) =>
        Assert.Equal([service], ErrorInsights.Diagnose($"{type}: failed", All).Services.Select(s => s.Service));

    [Fact]
    public void An_incident_that_began_after_the_error_is_not_its_cause()
    {
        Assert.Empty(Related(S3InLondon, Incident(), T0.AddHours(-2)));
        Assert.Single(Related(S3InLondon, Incident(), T0.AddMinutes(-20))); // incidents are often dated late
        Assert.Single(Related(S3InLondon, Incident(), T0.AddDays(1)));
    }

    [Fact]
    public void A_resources_own_location_stands_in_for_the_region()
    {
        var diagnosis = new ErrorDiagnosis(null, "", null, [new Dependency("shop.database.windows.net", 1433, "Azure SQL") { Provider = "azure", StatusNames = ["SQL Database"] }], [], FailureKind.Timeout);
        IReadOnlyList<RelatedIncident> In(string location, string region) =>
            IncidentRules.Related(diagnosis, [Incident("SQL Database", region, "azure", followed: true)], _ => location);

        Assert.False(Assert.Single(In("uksouth", "UK South")).CheckRegion);
        Assert.Empty(In("eastus", "East US 2"));
    }

    [Theory]
    [InlineData("sqs.eu-west-2.amazonaws.com", "eu-west-2")]
    [InlineData("exports.s3-eu-west-2.amazonaws.com", "eu-west-2")]
    [InlineData("exports.s3.dualstack.eu-west-2.amazonaws.com", "eu-west-2")]
    [InlineData("shop-1234567890.eu-west-2.elb.amazonaws.com", "eu-west-2")]
    [InlineData("orders-eu-west-1.c9abcdefghij.us-gov-west-1.rds.amazonaws.com", "us-gov-west-1")]
    [InlineData("exports-eu-west-1.s3.amazonaws.com", null)]
    [InlineData("s3.amazonaws.com", null)]
    [InlineData("europe-west2-aiplatform.googleapis.com", "europe-west2")]
    [InlineData("europe-west2-docker.pkg.dev", "europe-west2")]
    [InlineData("europe-west2-shop.cloudfunctions.net", "europe-west2")]
    [InlineData("pubsub.europe-west2.rep.googleapis.com", "europe-west2")]
    [InlineData("api-123456.europe-west2.run.app", "europe-west2")]
    [InlineData("us-east1-web.europe-west2-a.c.shop.internal", "europe-west2")]
    [InlineData("europe-west2-exports.storage.googleapis.com", null)]
    [InlineData("api-abc123-nw.a.run.app", null)]
    public void The_region_comes_from_the_host_but_not_from_a_resources_own_name(string host, string? region) =>
        Assert.Equal(region, All.Select(k => k.Describe(host, null)).First(d => d is not null)!.Region);

    [Theory]
    [InlineData("connection timed out: pubsub.googleapis.com:443", "gcp", "Google Cloud Pub/Sub")]
    [InlineData("connection timed out: shop.r2.cloudflarestorage.com:443", "cloudflare", "R2")]
    public void Google_cloud_and_cloudflare_services_are_known_by_their_status_page_names(string text, string provider, string service) =>
        Assert.Single(Related(text, Incident(service, null, provider)));

    [Fact]
    public void A_cloudflare_52x_is_your_own_server_so_no_cloudflare_incident_is_shown() =>
        Assert.Empty(Related("Response status code does not indicate success: 522 (https://shop.example.com)", Incident("CDN/Cache", null, "cloudflare", followed: true)));
}

public sealed class RelatedIncidentServiceTests
{
    /// <summary>Reads more than what's followed, as the public status pages do.</summary>
    private sealed class Fake(HealthEvent e, bool ownRead) : IServiceHealthProvider
    {
        public int Calls;

        public string Provider => "aws";

        public string SourceName => "status";

        public bool NeedsScopes => false;

        public IReadOnlyList<KnownEvent>? LastRead => ownRead ? [new(e, false, T0)] : null;

        public Task<ProviderResult<IReadOnlyList<HealthEvent>>> ListEventsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan history, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ProviderResult<IReadOnlyList<HealthEvent>>([e], []));
        }

        public Task<ProviderResult<IReadOnlyList<ResourceHealthStatus>>> ListUnhealthyResourcesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<ResourceHealthStatus>>([], []));

        public IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes) => [];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Incidents_come_from_what_was_already_read_without_asking_again(bool ownRead)
    {
        var e = new HealthEvent("aws", "i1", HealthEventKind.ServiceIssue, "Errors", true, "status") { Services = ["Amazon Simple Queue Service"], Regions = ["eu-west-2"] };
        var fake = new Fake(e, ownRead);
        var health = new ServiceHealthService([fake], new ExplanationEngine([]), new ManualTime(T0));
        var diagnosis = ErrorInsights.Diagnose("connection timed out: sqs.eu-west-2.amazonaws.com:443", [new AwsErrorKnowledge()]);

        Assert.Equal(ownRead ? 1 : 0, health.Related(diagnosis).Count); // nothing kept yet
        Assert.Equal(0, fake.Calls);

        await health.GetAsync([], CancellationToken.None, remember: true);
        Assert.Single(health.Related(diagnosis));
        Assert.Equal(1, fake.Calls);
    }
}
