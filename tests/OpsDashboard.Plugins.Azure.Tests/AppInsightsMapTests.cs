using System.Text.RegularExpressions;
using OpsDashboard.Core.Services;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class AppInsightsMapTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private const string Ai = "/subscriptions/s/resourceGroups/rg/providers/microsoft.insights/components/shop-ai";

    private static Dictionary<string, string?> Row(params (string Key, string? Value)[] values) => values.ToDictionary(v => v.Key, v => v.Value);

    private static Rows Rows(params Dictionary<string, string?>[] rows) => new(rows.Select(r => (IReadOnlyDictionary<string, string?>)r).ToList());

    private static Dictionary<string, string?> Service(string role, string window, long requests, long failures, double p95, string instance = "") =>
        Row(("role", role), ("window", window), ("requests", requests.ToString()), ("failures", failures.ToString()), ("p95", p95.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("instances", "2"), ("sampleInstance", instance));

    private static Dictionary<string, string?> Call(string source, string? callee, string target, string type, string window, long calls, long failures = 0, string codes = "[]") =>
        Row(("source", source), ("callee", callee), ("target", target), ("type", type), ("window", window), ("calls", calls.ToString()),
            ("failures", failures.ToString()), ("p95", "120"), ("codes", codes), ("sampleFailure", failures > 0 ? "op-123" : ""));

    private static readonly Dictionary<string, string> Sites = new(StringComparer.OrdinalIgnoreCase) { ["web-frontend"] = "app,linux", ["email-func"] = "functionapp" };

    [Fact]
    public void Identity_reads_instances_hosts_and_clues()
    {
        var identity = AppInsightsMap.Identity(
            Rows(Row(("cloud_RoleInstance", "LAPTOP-42"), ("items", "30"), ("lastSeen", "2026-11-02 09:15:00"), ("versions", "[\"1.5.0-dev\"]"), ("sdks", "[\"otel1.9.0\"]")),
                Row(("cloud_RoleInstance", "orders-7d9f8c6b5d-x2kqp"), ("items", "900"), ("lastSeen", null), ("versions", "[\"1.4.0\"]"), ("sdks", "[]"))),
            Rows(Row(("host", "localhost"), ("requests", "30")), Row(("host", ""), ("requests", "5"))),
            Rows(Row(("key", "host.name"), ("values", "LAPTOP-42"))));

        Assert.Equal(["orders-7d9f8c6b5d-x2kqp", "LAPTOP-42"], identity.Instances.Select(i => i.Name));
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 9, 15, 0, TimeSpan.Zero), identity.Instances[1].LastSeen);
        Assert.Equal(["otel1.9.0"], identity.Instances[1].Sdks);
        Assert.Equal([("localhost", 30L)], identity.Hosts);
        Assert.True(identity.RunsLocally && identity.MixedVersions);
        Assert.Equal([("host.name", "LAPTOP-42")], identity.Clues);
    }

    [Fact]
    public void Telemetry_with_no_service_name_is_shown_not_dropped()
    {
        var map = AppInsightsMap.Build(Ai, Rows(Service("", "now", 20000, 10, 200)), Rows(Call("", null, "sql-prod.database.windows.net | ordersdb", "SQL", "now", 500)), Sites, Hour);

        var unnamed = map.Nodes.Single(n => n.Kind == ServiceKind.Service);
        Assert.Equal(ServiceIdentity.NoName, unnamed.Name);
        Assert.Equal(20000, unnamed.Now.Count);
        Assert.Single(map.Edges, e => e.From == ServiceIdentity.NoName);
        Assert.Contains("cloud_RoleName == ''", AppInsightsMap.OperationsQuery(ServiceIdentity.NoName, Hour));
    }

    [Fact]
    public void Identity_queries_are_for_the_one_service()
    {
        foreach (var kql in new[] { AppInsightsMap.InstancesQuery("o'rders", Hour), AppInsightsMap.HostsQuery("o'rders", Hour), AppInsightsMap.CluesQuery("o'rders", Hour) })
        {
            Assert.Contains(@"cloud_RoleName == 'o\'rders'", kql);
            Assert.Contains("ago(60m)", kql);
        }
    }

    [Theory]
    [InlineData("shop--0000012-6c8d9f7b5-x2kqp", true)] // Container Apps replica
    [InlineData("shop--k4wzt9b-6c8d9f7b5-h7vmq", true)] // Container Apps, revision with a random suffix
    [InlineData("orders-api-7d9f8c6b5d-x2kqp", true)] // Kubernetes deployment
    [InlineData("LAPTOP-42", false)]
    [InlineData("DESKTOP-7D9F8C6-X2KQP", false)]
    [InlineData("johns-laptop-linux", false)]
    [InlineData("marks-macbook-pro", false)]
    [InlineData("DEV-M", false)]
    [InlineData("", false)]
    public void Replicas_are_told_from_peoples_machines(string instance, bool replica) =>
        Assert.Equal(replica, Regex.IsMatch(instance, AppInsightsMap.ReplicaPattern));

    [Theory]
    [InlineData("orders-db-0", true)] // stateful set
    [InlineData("orders-agent-x2kqp", true)] // daemon set or job
    [InlineData("orders-laptop", false)]
    [InlineData("orders", false)]
    public void Other_pods_are_recognised_by_their_suffix(string instance, bool pod) =>
        Assert.Equal(pod, Regex.IsMatch(instance, AppInsightsMap.PodSuffixPattern));

    [Fact]
    public void Localhost_requests_to_containers_are_not_a_local_run()
    {
        var exclude = $"not({AppInsightsMap.IsContainer})";

        // The page keeps every other host; the check only looks at localhost.
        Assert.Contains($"not({AppInsightsMap.IsLocalHost} and {AppInsightsMap.IsContainer})", AppInsightsMap.HostsQuery("shop", Hour));
        var check = AppInsightsTelemetry.LocalTrafficQuery(Hour);
        Assert.Contains($"{AppInsightsMap.IsLocalHost} and {exclude}", check);
        Assert.True(check.IndexOf(exclude, StringComparison.Ordinal) < check.IndexOf("summarize", StringComparison.Ordinal));

        // A pod suffix only counts on an instance named after its service.
        Assert.Contains("isnotempty(cloud_RoleName) and cloud_RoleInstance startswith strcat(cloud_RoleName, '-')", AppInsightsMap.IsContainer);
    }

    [Fact]
    public void Services_get_now_and_before_stats_and_where_they_run()
    {
        var map = AppInsightsMap.Build(Ai, Rows(
            Service("web-frontend", "now", 1000, 5, 300, "a1b2c3d4e5f6"),
            Service("web-frontend", "before", 900, 2, 250, "a1b2c3d4e5f6"),
            Service("orders-api", "now", 400, 0, 120, "orders-api-7d9f8c6b5d-x2kqp")), Rows(), Sites, Hour);

        var web = map.Nodes.Single(n => n.Id == "web-frontend");
        Assert.Equal(new TrafficStats(1000, 5, 300), web.Now);
        Assert.Equal(new TrafficStats(900, 2, 250), web.Before);
        Assert.Equal("App Service", web.Host);
        Assert.Equal([Ai], web.Origins);
        Assert.Equal("Kubernetes", map.Nodes.Single(n => n.Id == "orders-api").Host);
        Assert.Equal(TrafficStats.None, map.Nodes.Single(n => n.Id == "orders-api").Before);
    }

    [Fact]
    public void Correlated_calls_point_at_the_service_that_handled_them()
    {
        var map = AppInsightsMap.Build(Ai, Rows(Service("web-frontend", "now", 10, 0, 1), Service("orders-api", "now", 10, 0, 1)),
            Rows(Call("web-frontend", "orders-api", "10.0.0.5:8080", "Http", "now", 10, 2, "[\"500\",\"503\"]")), Sites, Hour);

        var edge = Assert.Single(map.Edges);
        Assert.Equal(("web-frontend", "orders-api", "HTTP"), (edge.From, edge.To, edge.Type));
        Assert.Equal(["500", "503"], edge.FailureCodes);
        Assert.Equal("op-123", edge.SampleFailure);
        Assert.Contains("op-123", edge.TraceCommand);
    }

    [Fact]
    public void Uncorrelated_calls_are_matched_by_host_name()
    {
        var map = AppInsightsMap.Build(Ai, Rows(Service("orders-api", "now", 10, 0, 1), Service("payments-api", "now", 10, 0, 1)),
            Rows(Call("orders-api", null, "payments-api.shop.svc.cluster.local:8080", "Http", "now", 10)), Sites, Hour);

        Assert.Equal("payments-api", Assert.Single(map.Edges).To);
    }

    [Theory]
    [InlineData("SQL", "shop-sql.database.windows.net | ordersdb", ServiceKind.Database, "ordersdb (shop-sql)")]
    [InlineData("Azure blob", "shopstore.blob.core.windows.net", ServiceKind.Storage, "shopstore")]
    [InlineData("Azure Service Bus", "shop-bus.servicebus.windows.net | orders", ServiceKind.Messaging, "shop-bus")]
    [InlineData("Redis", "shop-redis.redis.cache.windows.net:6380", ServiceKind.Cache, "shop-redis")]
    [InlineData("Azure DocumentDB", "shop-cosmos.documents.azure.com", ServiceKind.Database, "shop-cosmos")]
    [InlineData("Http", "api.stripe.com", ServiceKind.External, "api.stripe.com")]
    public void Dependencies_are_classified(string type, string target, ServiceKind kind, string name) =>
        Assert.Equal((kind, name), AppInsightsMap.Classify(type, target));

    [Fact]
    public void Calls_in_both_windows_are_kept_apart_and_in_process_calls_are_ignored()
    {
        var map = AppInsightsMap.Build(Ai, Rows(Service("orders-api", "now", 10, 0, 1)),
            Rows(
                Call("orders-api", null, "shop-sql.database.windows.net | ordersdb", "SQL", "now", 300),
                Call("orders-api", null, "shop-sql.database.windows.net | ordersdb", "SQL", "before", 250),
                Call("orders-api", null, "Compute", "InProc", "now", 999)), Sites, Hour);

        var edge = Assert.Single(map.Edges);
        Assert.Equal(300, edge.Now.Count);
        Assert.Equal(250, edge.Before.Count);
        Assert.Equal(ServiceKind.Database, map.Nodes.Single(n => n.Id == edge.To).Kind);
    }

    [Fact]
    public void Calls_to_services_seen_in_another_resource_are_relinked_after_merging()
    {
        var front = AppInsightsMap.Build("ai-front", Rows(Service("web-frontend", "now", 10, 0, 1)),
            Rows(Call("web-frontend", null, "orders-api.azurewebsites.net", "Http", "now", 10)), Sites, Hour);
        var back = AppInsightsMap.Build("ai-back", Rows(Service("orders-api", "now", 10, 0, 1)), Rows(), Sites, Hour);
        Assert.Contains(front.Nodes, n => n.Kind == ServiceKind.External);

        var map = AppInsightsMap.Relink(ServiceMapMerge.Merge([front, back], Hour));

        Assert.Equal("orders-api", Assert.Single(map.Edges).To);
        Assert.DoesNotContain(map.Nodes, n => n.Kind == ServiceKind.External);
    }

    [Theory]
    [InlineData("email-func", "x", "Function App")]
    [InlineData("web-frontend", "abc", "App Service")]
    [InlineData("orders-api", "orders-api-7d9f8c6b5d-x2kqp", "Kubernetes")]
    [InlineData("orders-db", "orders-db-0", "Kubernetes")]
    [InlineData("worker", "WORKSTATION-17", null)]
    public void Hosts_are_recognised(string role, string instance, string? host) =>
        Assert.Equal(host, AppInsightsMap.HostOf(role, instance, Sites));

    [Fact]
    public void Queries_compare_two_windows_of_the_chosen_length()
    {
        Assert.Contains("let w = 15m;", AppInsightsMap.ServicesQuery(TimeSpan.FromMinutes(15)));
        Assert.Contains("ago(2 * w)", AppInsightsMap.CallsQuery(Hour));
        Assert.Contains("cloud_RoleName == 'it\\'s'", AppInsightsMap.OperationsQuery("it's", Hour));
    }
}
