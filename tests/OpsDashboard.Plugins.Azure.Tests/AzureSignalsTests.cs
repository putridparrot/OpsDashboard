using System.Text.Json;
using Azure.Core;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Plugins.Azure.Tests;

public class AzureSignalsTests
{
    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static double? Reduce(string id, string data) =>
        AzureMetricCatalog.Reduce([Json("{\"timeseries\":[{\"data\":[" + data + "]}]}")], AzureMetricCatalog.All.Single(m => m.SignalId == id));

    [Fact]
    public void Reduces_points_to_the_peak_the_total_or_the_dip()
    {
        Assert.Equal(91.5, Reduce("metric.sql.cpu", "{\"maximum\":12},{\"maximum\":91.5},{\"timeStamp\":\"x\"}"));
        Assert.Equal(5, Reduce("metric.site.5xx", "{\"total\":2},{\"total\":3}"));
        Assert.Equal(98.2, Reduce("metric.storage.availability", "{\"average\":100},{\"average\":98.2}"));
        Assert.Equal(4, Reduce("metric.cosmos.throttled", "{\"count\":4}"));
    }

    [Fact]
    public void No_points_means_none_for_a_count_and_unknown_otherwise()
    {
        Assert.Equal(0, Reduce("metric.site.5xx", ""));
        Assert.Null(Reduce("metric.sql.cpu", ""));
        Assert.Null(AzureMetricCatalog.Reduce([], AzureMetricCatalog.All[0]));
    }

    [Fact]
    public void Database_subjects_name_their_server()
    {
        Assert.Equal("sql1/orders", AzureMetricCatalog.Subject("/subscriptions/s/resourceGroups/g/providers/Microsoft.Sql/servers/sql1/databases/orders"));
        Assert.Equal("kv1", AzureMetricCatalog.Subject("/subscriptions/s/resourceGroups/g/providers/Microsoft.KeyVault/vaults/kv1"));
    }

    [Fact]
    public void Metric_ids_are_unique_and_the_filter_is_escaped()
    {
        Assert.Equal(AzureMetricCatalog.All.Count, AzureMetricCatalog.All.Select(m => m.SignalId).Distinct().Count());
        Assert.EndsWith("&$filter=StatusCode%20eq%20%27429%27", AzureMetricCatalog.Url("/x", AzureMetricCatalog.All.Single(m => m.SignalId == "metric.cosmos.throttled")));
    }

    [Fact]
    public void A_node_pool_only_has_a_limit_when_it_autoscales()
    {
        var auto = AzureSignalSources.NodePoolSample(Json("""{"id":"/aks","name":"aks1","pool":"user","nodes":4,"autoscale":true,"maxNodes":5}"""));
        var manual = AzureSignalSources.NodePoolSample(Json("""{"id":"/aks","name":"aks1","pool":"sys","nodes":3,"autoscale":null,"maxNodes":null}"""));

        Assert.Equal(("aks1/user", 4, 5), (auto.Subject, auto.Value, auto.Limit));
        Assert.Equal((3, null), (manual.Value, manual.Limit));
    }

    [Fact]
    public void Quotas_with_nothing_used_are_left_out()
    {
        const string name = """ "name":{"value":"cores","localizedValue":"Total Regional vCPUs"} """;

        var used = AzureSignalSources.QuotaSample(Json("{\"currentValue\":8,\"limit\":10," + name + "}"), "guid", "Prod", "uksouth");

        Assert.Equal(("Prod/uksouth/Total Regional vCPUs", 8, 10, "/subscriptions/guid"), (used!.Subject, used.Value, used.Limit, used.ResourceId));
        Assert.Null(AzureSignalSources.QuotaSample(Json("{\"currentValue\":0,\"limit\":10," + name + "}"), "guid", "Prod", "uksouth"));
    }

    [Fact]
    public void Failures_with_one_reason_are_one_blind_spot()
    {
        var spots = AzureSignalSources.Failures("src", [("d", "no role"), ("a", "no role"), ("b", "no role"), ("c", "no role"), ("z", "timeout")]).ToList();

        Assert.Equal(["a, b, c and 1 more", "z"], spots.Select(s => s.What));
    }

    [Fact]
    public void Queries_stay_inside_the_scopes()
    {
        IReadOnlyList<CloudScope> scopes = [AzureScopes.ResourceGroup("sub1", "rg1")];

        Assert.All(
            [AzureSignalSources.MetricResourcesQuery(scopes), AzureSignalSources.PlacesQuery(scopes), AzureSignalSources.NodePoolQuery(scopes)],
            q => Assert.Contains("resourceGroup =~ 'rg1'", q));
    }

    [Fact]
    public async Task Tokens_are_reused_until_they_nearly_expire()
    {
        var credential = new CountingCredential { ExpiresIn = TimeSpan.FromHours(1) };
        var http = new ArmHttp(credential);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => http.TokenAsync("a", TestContext.Current.CancellationToken)));
        Assert.Equal(1, credential.Calls);
        await http.TokenAsync("b", TestContext.Current.CancellationToken);
        Assert.Equal(2, credential.Calls);

        var expiring = new CountingCredential { ExpiresIn = TimeSpan.FromMinutes(2) };
        http = new ArmHttp(expiring);
        await http.TokenAsync("a", TestContext.Current.CancellationToken);
        await http.TokenAsync("a", TestContext.Current.CancellationToken);
        Assert.Equal(2, expiring.Calls);
    }

    private sealed class CountingCredential : TokenCredential
    {
        public int Calls;

        public TimeSpan ExpiresIn { get; init; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new($"t{Interlocked.Increment(ref Calls)}", DateTimeOffset.UtcNow + ExpiresIn);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(GetToken(requestContext, cancellationToken));
    }
}
