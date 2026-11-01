using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Tests;

public sealed class PortalLinksTests
{
    private static string? Url(string provider, string id) => PortalLinks.For(provider, id)?.Url;

    [Fact]
    public void Azure_resources_and_subscriptions_open_in_the_portal()
    {
        const string id = "/subscriptions/111/resourceGroups/rg/providers/Microsoft.Web/sites/app";

        Assert.Equal($"https://portal.azure.com/#resource{id}/overview", Url("azure", id));
        Assert.Equal("https://portal.azure.com/#resource/subscriptions/0f5b1a8e-6c2b-4b5e-9a5e-2d3c4b5a6f70/overview",
            Url("azure", "0f5b1a8e-6c2b-4b5e-9a5e-2d3c4b5a6f70"));
        Assert.Null(Url("azure", "shop/Pod/web-1"));
    }

    [Theory]
    [InlineData("arn:aws:lambda:eu-west-2:123456789012:function:orders", "https://console.aws.amazon.com/go/view?arn=arn%3Aaws%3Alambda%3Aeu-west-2%3A123456789012%3Afunction%3Aorders")]
    [InlineData("arn:aws-cn:s3:::bucket", "https://console.amazonaws.cn/go/view?arn=arn%3Aaws-cn%3As3%3A%3A%3Abucket")]
    [InlineData("arn:aws-us-gov:ec2:us-gov-west-1:1:instance/i-1", "https://console.amazonaws-us-gov.com/go/view?arn=arn%3Aaws-us-gov%3Aec2%3Aus-gov-west-1%3A1%3Ainstance%2Fi-1")]
    public void Aws_resources_open_through_the_arn_deep_link(string arn, string expected) =>
        Assert.Equal(expected, Url("aws", arn));

    [Fact]
    public void Things_that_are_not_arns_get_no_aws_link() => Assert.Null(Url("aws", "i-0123456789"));

    [Theory]
    [InlineData("//compute.googleapis.com/projects/shop/zones/europe-west2-a/instances/vm-1", "compute/instancesDetail/zones/europe-west2-a/instances/vm-1?project=shop")]
    [InlineData("//container.googleapis.com/projects/shop/locations/europe-west2/clusters/prod", "kubernetes/clusters/details/europe-west2/prod/details?project=shop")]
    [InlineData("//run.googleapis.com/projects/shop/locations/europe-west2/services/orders", "run/detail/europe-west2/orders?project=shop")]
    [InlineData("//cloudfunctions.googleapis.com/projects/shop/locations/europe-west2/functions/mailer", "functions/details/europe-west2/mailer?project=shop")]
    [InlineData("//storage.googleapis.com/projects/_/buckets/shop-assets", "storage/browser/shop-assets")]
    [InlineData("//cloudsql.googleapis.com/projects/shop/instances/orders-db", "sql/instances/orders-db/overview?project=shop")]
    [InlineData("//pubsub.googleapis.com/projects/shop/topics/orders", "cloudpubsub/topic/detail/orders?project=shop")]
    [InlineData("//redis.googleapis.com/projects/shop/locations/europe-west2/instances/cache", "home/dashboard?project=shop")]
    public void Gcp_resources_open_on_their_console_page(string name, string page) =>
        Assert.Equal($"{PortalLinks.GoogleConsole}/{page}", Url("gcp", name));

    [Fact]
    public void Other_providers_get_no_portal_link() => Assert.Null(Url("kubeconfig", "kubeconfig:docker-desktop"));
}
