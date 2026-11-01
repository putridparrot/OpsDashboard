using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class ServiceHealthTests
{
    private const string Sub = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public void Event_query_covers_the_subscriptions_and_active_or_recent_events()
    {
        var kql = ServiceHealthGraph.EventsQuery([Sub], TimeSpan.FromDays(30));

        Assert.StartsWith("ServiceHealthResources\n", kql);
        Assert.Contains($"subscriptionId in~ ('{Sub}')", kql);
        Assert.Contains("ago(30d)", kql);
        Assert.Equal("false", ServiceHealthGraph.SubscriptionFilter([]));
    }

    [Fact]
    public void Events_are_parsed_with_their_impact()
    {
        const string json = $$"""
            [{"id":"/subscriptions/{{Sub}}/providers/Microsoft.ResourceHealth/events/ABC-123","subscriptionId":"{{Sub}}","trackingId":"ABC-123",
              "eventType":"PlannedMaintenance","status":"Active","title":"SQL maintenance","summary":"<p>We&#39;ll patch <b>SQL</b>.</p><p>Second</p>",
              "impactStart":"2026-11-03T01:00:00Z","impactEnd":"2026-11-03T05:00:00Z","updated":"2026-11-01T09:00:00Z",
              "impact":[{"ImpactedService":"SQL Database","ImpactedRegions":[{"ImpactedRegion":"UK South"},{"ImpactedRegion":"UK West"}]}]}]
            """;

        var e = Assert.Single(ServiceHealthGraph.ParseEvents(json));

        Assert.Equal((HealthEventKind.PlannedMaintenance, true, "ABC-123"), (e.Kind, e.Active, e.Id));
        Assert.Equal(["SQL Database"], e.Services);
        Assert.Equal(["UK South", "UK West"], e.Regions);
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 1, 0, 0, TimeSpan.Zero), e.Start);
        Assert.Equal("We'll patch SQL.\nSecond", e.Summary);
    }

    [Theory]
    [InlineData("ServiceIssue", HealthEventKind.ServiceIssue)]
    [InlineData("SecurityAdvisory", HealthEventKind.SecurityAdvisory)]
    [InlineData("EmergingIssues", HealthEventKind.HealthAdvisory)]
    public void Event_types_map_to_kinds(string type, HealthEventKind kind) => Assert.Equal(kind, ServiceHealthGraph.Kind(type));

    [Fact]
    public void Unhealthy_resources_are_kept_only_inside_the_chosen_resource_groups()
    {
        var inGroup = $"/subscriptions/{Sub}/resourceGroups/rg-web/providers/Microsoft.Web/sites/app";
        var elsewhere = $"/subscriptions/{Sub}/resourceGroups/rg-other/providers/Microsoft.Web/sites/x";

        Assert.True(ServiceHealthGraph.InScopes(inGroup, [AzureScopes.ResourceGroup(Sub, "rg-web")]));
        Assert.False(ServiceHealthGraph.InScopes(elsewhere, [AzureScopes.ResourceGroup(Sub, "rg-web")]));
        Assert.True(ServiceHealthGraph.InScopes(elsewhere, [AzureScopes.Subscription(Sub)]));
    }

    [Fact]
    public void Query_rows_become_a_table_with_the_union_of_columns()
    {
        var (columns, rows) = QueryTables.FromObjectRows(["""[{"name":"a","count":1},{"name":"b","tags":{"x":"y"}}]"""], 10);

        Assert.Equal(["name", "count", "tags"], columns);
        Assert.Equal(["a", "1", null], rows[0]);
        Assert.Equal(["b", null, """{"x":"y"}"""], rows[1]);
    }

    [Fact]
    public void Query_commands_are_single_line_cli_commands()
    {
        var queries = new AzureQueries(null!, new FakeCredential(), null!);
        var graph = new Core.Queries.QueryRequest("azure", AzureQueries.ResourceGraphKind, "Resources\n| count", [AzureScopes.Subscription(Sub)]);
        var logs = graph with { Kind = AzureQueries.LogAnalyticsKind, TargetId = "/subscriptions/s/resourceGroups/r/providers/microsoft.insights/components/ai" };

        Assert.Equal($"az graph query -q \"Resources | count\" --subscriptions {Sub} --first 1000", queries.DescribeCommand(graph));
        Assert.StartsWith("az monitor app-insights query --ids /subscriptions/s/", queries.DescribeCommand(logs));
    }

    private sealed class FakeCredential : global::Azure.Core.TokenCredential
    {
        public override global::Azure.Core.AccessToken GetToken(global::Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) => default;

        public override ValueTask<global::Azure.Core.AccessToken> GetTokenAsync(global::Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) => default;
    }
}
