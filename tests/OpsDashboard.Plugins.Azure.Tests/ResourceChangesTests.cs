using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class ResourceChangesTests
{
    private const string Sub = "11111111-1111-1111-1111-111111111111";
    private static readonly DateTimeOffset From = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Query_covers_the_range_whole_subscriptions_and_resource_groups()
    {
        var kql = ResourceChangesGraph.Query([AzureScopes.Subscription(Sub), AzureScopes.ResourceGroup(Sub, "rg-web")], From, From.AddDays(1));

        Assert.StartsWith("resourcechanges", kql);
        Assert.Contains("between (datetime(2026-11-01T09:00:00Z) .. datetime(2026-11-02T09:00:00Z))", kql);
        Assert.Contains($"subscriptionId =~ '{Sub}'", kql);
        Assert.Contains($"(subscriptionId =~ '{Sub}' and rg =~ 'rg-web')", kql);
        Assert.Contains("| where false", ResourceChangesGraph.Query([], From, From));
    }

    [Fact]
    public void Rows_become_changes_with_who_and_what()
    {
        var json = """
            [{"changeTime":"2026-11-02T15:32:00Z","target":"/subscriptions/SUB/resourceGroups/rg/providers/Microsoft.Web/sites/orders-api",
              "targetType":"microsoft.web/sites","changeType":"Update","changedBy":"dev@contoso.com","clientType":"Azure Portal",
              "changed":["properties.siteConfig.appSettings","tags","a","b","c"]},
             {"changeTime":"2026-11-02T15:40:00Z","target":"/subscriptions/SUB/resourceGroups/rg/providers/Microsoft.Sql/servers/db","changeType":"Delete","changedBy":"Unspecified","clientType":"Unspecified"},
             {"changeTime":"not a time","target":"/x"}]
            """.Replace("SUB", Sub);

        var changes = ResourceChangesGraph.Parse(json, "Azure resource changes");

        Assert.Equal(2, changes.Count);
        var update = changes[0];
        Assert.Equal(("Changed orders-api", ChangeKind.Change, "dev@contoso.com"), (update.Title, update.Kind, update.Actor));
        Assert.Equal("microsoft.web/sites: properties.siteConfig.appSettings, tags, a, b and 1 more (Azure Portal)", update.Detail);
        Assert.EndsWith("/sites/orders-api/changeAnalysis", update.Link);
        Assert.Equal(("Deleted db", null), (changes[1].Title, changes[1].Actor));
    }
}
