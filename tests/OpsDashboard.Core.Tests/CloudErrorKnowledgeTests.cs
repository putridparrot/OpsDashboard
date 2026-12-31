using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Aws;
using OpsDashboard.Plugins.Cloudflare;
using OpsDashboard.Plugins.Gcp;

namespace OpsDashboard.Core.Tests;

/// <summary>AWS, Google Cloud and Cloudflare error text, read with all three plugins' knowledge at once, as the app does.</summary>
public sealed class CloudErrorKnowledgeTests
{
    private static readonly IReadOnlyList<IErrorKnowledge> All = [new AwsErrorKnowledge(), new GcpErrorKnowledge(), new CloudflareErrorKnowledge()];

    [Theory]
    [InlineData("orders.c9abcdefghij.eu-west-2.rds.amazonaws.com", "aws", "Amazon RDS", "orders")]
    [InlineData("orders.cluster-ro-c9abcdefghij.eu-west-2.rds.amazonaws.com", "aws", "Amazon RDS", "orders")]
    [InlineData("orders.abc123.0001.euw2.cache.amazonaws.com", "aws", "Amazon ElastiCache", "orders")]
    [InlineData("master.orders.abc123.euw2.cache.amazonaws.com", "aws", "Amazon ElastiCache", "orders")]
    [InlineData("shop.exports.s3.eu-west-2.amazonaws.com", "aws", "Amazon S3", "shop.exports")]
    [InlineData("s3.amazonaws.com", "aws", "Amazon S3", null)]
    [InlineData("sqs.eu-west-2.amazonaws.com", "aws", "Amazon SQS", null)]
    [InlineData("api.ecr.eu-west-2.amazonaws.com", "aws", "Amazon ECR (container images)", null)]
    [InlineData("123456789012.dkr.ecr.eu-west-2.amazonaws.com", "aws", "Amazon ECR (container images)", null)]
    [InlineData("shop-1234567890.eu-west-2.elb.amazonaws.com", "aws", "Elastic Load Balancing", "shop-1234567890")]
    [InlineData("abc123.execute-api.eu-west-2.amazonaws.com", "aws", "API Gateway", "abc123")]
    [InlineData("abc123.lambda-url.eu-west-2.on.aws", "aws", "Lambda function URL", "abc123")]
    [InlineData("ip-10-0-0-1.eu-west-2.compute.internal", "aws", "EC2 instance", null)]
    [InlineData("something-new.eu-west-2.amazonaws.com", "aws", "AWS service", null)]
    [InlineData("pubsub.googleapis.com", "gcp", "Pub/Sub", null)]
    [InlineData("europe-west2-aiplatform.googleapis.com", "gcp", "Vertex AI", null)]
    [InlineData("shop-exports.storage.googleapis.com", "gcp", "Cloud Storage", "shop-exports")]
    [InlineData("orders-abc123-nw.a.run.app", "gcp", "Cloud Run", "orders-abc123-nw")]
    [InlineData("europe-west2-docker.pkg.dev", "gcp", "Artifact Registry (container images)", null)]
    [InlineData("web-1.europe-west2-a.c.shop-prod.internal", "gcp", "Compute Engine VM", "web-1")]
    [InlineData("something-new.googleapis.com", "gcp", "Google Cloud API", null)]
    [InlineData("shop.me.workers.dev", "cloudflare", "Cloudflare Workers", "shop")]
    [InlineData("abc123.r2.cloudflarestorage.com", "cloudflare", "Cloudflare R2", "abc123")]
    [InlineData("api.cloudflare.com", "cloudflare", "Cloudflare API", null)]
    public void Service_hosts_are_named(string host, string provider, string service, string? name)
    {
        var dep = Assert.Single(ErrorInsights.Dependencies($"Connection to https://{host}:443/x failed", All));

        Assert.Equal((host, 443, provider, service, name), (dep.Host, dep.Port, dep.Provider, dep.Service, dep.ResourceName));
    }

    [Theory]
    [InlineData("see https://docs.aws.amazon.com/x and https://console.cloud.google.com/apis and https://support.cloudflare.com/y")]
    [InlineData("""{"@type": "type.googleapis.com/google.rpc.ErrorInfo", "domain": "googleapis.com", "scope": "https://www.googleapis.com/auth/cloud-platform"}""")]
    public void Docs_consoles_and_type_names_are_not_dependencies(string text) => Assert.Empty(ErrorInsights.Dependencies(text, All));

    [Theory]
    [InlineData("User: arn:aws:sts::123456789012:assumed-role/orders/i-1 is not authorized to perform: sqs:ReceiveMessage on resource: arn:aws:sqs:eu-west-2:123456789012:orders because no identity-based policy allows it", "Not allowed: sqs:ReceiveMessage", FailureKind.Auth, "no policy that allows")]
    [InlineData("is not authorized to perform: ec2:DescribeInstances with an explicit deny in a service control policy", "Not allowed: ec2:DescribeInstances", FailureKind.Auth, "organisation's service control policy")]
    [InlineData("is not authorized to perform: s3:GetObject on resource: \"x\" with an explicit deny in a resource-based policy", "Not allowed: s3:GetObject", FailureKind.Auth, "explicitly denies")]
    [InlineData("Amazon.S3.AmazonS3Exception: The specified key does not exist. ErrorCode: NoSuchKey", "NoSuchKey", FailureKind.NotFound, "no object")]
    [InlineData("botocore.exceptions.ClientError: An error occurred (ExpiredToken) when calling the GetObject operation", "ExpiredToken", FailureKind.Auth, "expired")]
    [InlineData("An error occurred (ThrottlingException) when calling the DescribeStacks operation: Rate exceeded", "ThrottlingException", FailureKind.Throttled, "Back off")]
    [InlineData("2027-01-01T00:00:00Z 1234 Task timed out after 3.00 seconds", "Lambda timeout", FailureKind.Timeout, "3.00 s")]
    [InlineData("Unable to locate credentials. You can configure credentials by running \"aws configure\".", "No AWS credentials", FailureKind.Auth, "no role is attached")]
    [InlineData("Permission 'secretmanager.versions.access' denied for resource 'projects/shop' (google.api_core)", "Missing permission: secretmanager.versions.access", FailureKind.Auth, "no role that includes")]
    [InlineData("orders@shop.iam.gserviceaccount.com does not have storage.objects.get access to the Google Cloud Storage object.", "Missing permission: storage.objects.get", FailureKind.Auth, "no role that includes")]
    [InlineData("Cloud Pub/Sub API has not been used in project 1234 before or it is disabled.", "API not enabled", FailureKind.Config, "isn't turned on")]
    [InlineData("google.api_core.exceptions.ResourceExhausted: 429 RESOURCE_EXHAUSTED", "RESOURCE_EXHAUSTED", FailureKind.Throttled, "quota")]
    [InlineData("Status(StatusCode=\"DeadlineExceeded\") calling pubsub.googleapis.com", "DEADLINE_EXCEEDED", FailureKind.Timeout, "deadline")]
    [InlineData("Your default credentials were not found. To set up Application Default Credentials, see x", "No Google credentials", FailureKind.Auth, "gcloud auth application-default login")]
    [InlineData("Response status code does not indicate success: 522 ().", "HTTP 522", FailureKind.Timeout, "couldn't open a connection")]
    [InlineData("status code 521", "HTTP 521", FailureKind.Refused, "refused Cloudflare")]
    [InlineData("HTTP 526", "HTTP 526", FailureKind.Tls, "certificate")]
    [InlineData("HTTP 403\nerror code: 1020", "Cloudflare 1020", FailureKind.Auth, "WAF")]
    [InlineData("Error 1033 Ray ID: 8abc Cloudflare Tunnel error", "Cloudflare 1033", FailureKind.Refused, "cloudflared")]
    [InlineData("<html><title>Just a moment...</title>", "Cloudflare challenge", FailureKind.Auth, "bots")]
    public void Codes_are_explained_with_the_kind_of_failure(string text, string code, FailureKind kind, string meaning)
    {
        var d = ErrorInsights.Diagnose(text, All);

        Assert.Contains(meaning, Assert.Single(d.Known, k => k.Code == code).Meaning);
        Assert.Equal(kind, d.Kind);
    }

    [Theory]
    [InlineData("Azure Storage: AccessDenied for container exports")]
    [InlineData("orders-api: PERMISSION_DENIED, the user can't cancel this order")]
    [InlineData("Status(StatusCode=\"Unavailable\", Detail=\"failed to connect to orders.shop.svc.cluster.local\")")]
    [InlineData("MySQL: Error Code: 1020. Record has changed since last read in table 'orders'")]
    [InlineData("522 items processed")]
    [InlineData("took 522 ms, order 1016")]
    [InlineData("Elasticsearch ResourceNotFoundException: no such index")]
    public void Look_alikes_from_other_systems_are_left_alone(string text) =>
        Assert.Empty(All.SelectMany(k => k.Known(text)));

    [Fact]
    public void Wording_that_says_the_kind_of_failure_wins_over_the_code() =>
        Assert.Equal(FailureKind.Timeout, ErrorInsights.Diagnose("HTTP 526, then the retry timed out", All).Kind);

    [Fact]
    public void Each_plugin_adds_its_knowledge_to_the_app()
    {
        using var db = LocalDatabase.InMemory();
        IOpsPlugin[] plugins = [new AwsPlugin(), new GcpPlugin(), new CloudflarePlugin()];
        var catalog = new PluginCatalog(plugins.Select(p => new LoadedPlugin(p.Id, p.Name, "", p.GetType().Assembly, p, true)).ToList(), []);
        using var services = new ServiceCollection().AddLogging().AddOpsDashboardCore(db, catalog).BuildServiceProvider();

        var knowledge = services.GetRequiredService<ErrorInsightService>().Knowledge;

        Assert.Equal(3, knowledge.Count(k => k is AwsErrorKnowledge or GcpErrorKnowledge or CloudflareErrorKnowledge));
    }
}
