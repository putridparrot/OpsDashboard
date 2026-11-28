using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Tests;

public sealed class CloudScopeTests
{
    private static readonly CloudScope Group =
        new("azure", ScopeKinds.ResourceGroup, "/subscriptions/s1/resourceGroups/payments-dev-rg", "payments-dev-rg");

    [Theory]
    [InlineData("", true)]
    [InlineData("dev-rg", true)]
    [InlineData("DEV-RG", true)]
    [InlineData("payments dev", true)]
    [InlineData("s1", true)]
    [InlineData("prod-rg", false)]
    [InlineData("payments prod", false)]
    public void Filter_text_matches_partial_names_and_ids(string filter, bool matches) =>
        Assert.Equal(matches, Group.Matches(filter));

    [Fact]
    public void Scopes_without_a_display_name_match_on_id() =>
        Assert.True(new CloudScope("azure", ScopeKinds.Subscription, "3f2a9c10-77d4").Matches("3f2a"));
}
