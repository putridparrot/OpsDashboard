using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class ResourceGraphTests
{
    private const string Sub1 = "11111111-1111-1111-1111-111111111111";
    private const string Sub2 = "22222222-2222-2222-2222-222222222222";

    [Fact]
    public void Query_filters_whole_subscriptions_and_single_resource_groups()
    {
        var kql = ResourceGraph.BuildQuery([AzureScopes.Subscription(Sub1), AzureScopes.ResourceGroup(Sub2, "rg-web")], new ResourceQuery());

        Assert.Contains($"subscriptionId =~ '{Sub1}'", kql);
        Assert.Contains($"(subscriptionId =~ '{Sub2}' and resourceGroup =~ 'rg-web')", kql);
        Assert.StartsWith("Resources\n| where ", kql);
        Assert.EndsWith("| order by name asc", kql);
    }

    [Fact]
    public void Query_with_no_scopes_matches_nothing() =>
        Assert.Contains("| where false", ResourceGraph.BuildQuery([], new ResourceQuery()));

    [Fact]
    public void Search_text_and_type_are_added_as_filters()
    {
        var kql = ResourceGraph.BuildQuery([AzureScopes.Subscription(Sub1)], new ResourceQuery(" web ", "microsoft.web/sites"));

        Assert.Contains("name contains 'web' or type contains 'web' or resourceGroup contains 'web'", kql);
        Assert.Contains("| where type =~ 'microsoft.web/sites'", kql);
    }

    [Theory]
    [InlineData("it's", @"'it\'s'")]
    [InlineData(@"back\slash", @"'back\\slash'")]
    [InlineData("' or 1==1 //", @"'\' or 1==1 //'")]
    public void Literals_are_escaped_so_search_text_cannot_change_the_query(string value, string expected) =>
        Assert.Equal(expected, ResourceGraph.Literal(value));

    [Fact]
    public void Command_is_a_single_line_az_graph_query_with_the_subscriptions()
    {
        var command = ResourceGraph.Command([AzureScopes.Subscription(Sub1), AzureScopes.ResourceGroup(Sub1, "rg")], new ResourceQuery(MaxResults: 5000));

        Assert.StartsWith("az graph query -q \"Resources | where ", command);
        Assert.DoesNotContain("\n", command);
        Assert.EndsWith($"--subscriptions {Sub1} --first 1000", command);
    }

    [Fact]
    public void Rows_are_read_into_cloud_resources()
    {
        const string json = """
            [
              {"id":"/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/sites/app","name":"app","type":"microsoft.web/sites",
               "location":"uksouth","resourceGroup":"rg","subscriptionId":"s","tags":{"team":"ops","cost":42}},
              {"id":"/x","name":"bare","type":"t","tags":null}
            ]
            """;

        var rows = ResourceGraph.ParseRows(json);

        Assert.Equal(2, rows.Count);
        var app = rows[0];
        Assert.Equal(("app", "microsoft.web/sites", "uksouth", "rg", "s"), (app.Name, app.Type, app.Location, app.Group, app.ScopeId));
        Assert.Equal("ops", app.Tags["team"]);
        Assert.Equal("42", app.Tags["cost"]);
        Assert.Equal(ResourceGraph.SourceName, app.Source);
        Assert.Equal(ProviderNames.Azure, app.Provider);
        Assert.Null(rows[1].Location);
        Assert.Empty(rows[1].Tags);
    }

    [Fact]
    public void Subscriptions_the_sign_in_cannot_see_are_reported() =>
        Assert.Equal([Sub2], ResourceGraph.Inaccessible([Sub1, Sub2], [Sub1.ToUpperInvariant()]));

    [Fact]
    public void Resource_group_scopes_know_their_subscription_and_name()
    {
        var group = AzureScopes.ResourceGroup(Sub1, "rg-web");

        Assert.Equal(Sub1, AzureScopes.SubscriptionIdOf(group));
        Assert.Equal("rg-web", AzureScopes.ResourceGroupNameOf(group));
        Assert.Equal([Sub1], ResourceGraph.SubscriptionIds([group, AzureScopes.Subscription(Sub1)]));
    }

    [Fact]
    public void Discovery_maps_a_resource_group_to_its_subscription_and_cli_commands()
    {
        var discovery = new AzureScopeDiscovery(null!);
        var group = AzureScopes.ResourceGroup(Sub1, "rg-web");

        Assert.True(discovery.GetParent(group)!.SameAs(AzureScopes.Subscription(Sub1)));
        Assert.Null(discovery.GetParent(AzureScopes.Subscription(Sub1)));
        Assert.Equal($"az group show --subscription {Sub1} --name rg-web", discovery.ShowScopeCommand(group));
        Assert.Equal($"az account show --subscription {Sub1}", discovery.ShowScopeCommand(AzureScopes.Subscription(Sub1)));
    }

    [Fact]
    public void Telemetry_sources_belong_to_their_subscription_but_stay_out_of_resource_queries()
    {
        var discovery = new AzureScopeDiscovery(null!);
        var appInsights = AzureScopes.Telemetry($"/subscriptions/{Sub2}/resourceGroups/monitoring/providers/Microsoft.Insights/components/shop-ai");
        var group = AzureScopes.ResourceGroup(Sub1, "rg-web");

        Assert.Equal("shop-ai", appInsights.DisplayName);
        Assert.True(discovery.GetParent(appInsights)!.SameAs(AzureScopes.Subscription(Sub2)));
        Assert.Equal($"az resource show --ids {appInsights.Id}", discovery.ShowScopeCommand(appInsights));
        Assert.Null(AzureScopes.SubscriptionIdOf(appInsights));
        Assert.Equal([Sub1], ResourceGraph.SubscriptionIds([group, appInsights]));
        Assert.DoesNotContain(Sub2, ResourceGraph.ScopeFilter([group, appInsights]));
        Assert.Equal([appInsights], AzureScopes.TelemetrySources([group, appInsights]));
    }
}
