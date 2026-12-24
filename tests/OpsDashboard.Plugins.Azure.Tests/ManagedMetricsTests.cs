using global::Azure;

namespace OpsDashboard.Plugins.Azure.Tests;

public class ManagedMetricsTests
{
    private static readonly RequestFailedException Unsupported = new(400, "Failed to find metric configuration"), Denied = new(403, "denied");

    [Fact]
    public void Metrics_that_were_read_have_no_failure() => Assert.Null(ManagedGraph.Failure([null, null]));

    [Fact]
    public void A_metric_the_tier_does_not_offer_is_not_a_failure() => Assert.Null(ManagedGraph.Failure([null, Unsupported]));

    [Fact]
    public void Anything_else_is_even_when_the_rest_was_read() => Assert.Same(Denied, ManagedGraph.Failure([null, Unsupported, Denied]));

    [Fact]
    public void Nothing_read_at_all_is_a_failure() => Assert.Same(Unsupported, ManagedGraph.Failure([Unsupported, Unsupported]));
}
