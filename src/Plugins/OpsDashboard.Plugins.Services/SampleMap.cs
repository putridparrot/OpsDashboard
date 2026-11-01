using OpsDashboard.Core.Services;

namespace OpsDashboard.Plugins.Services;

/// <summary>A made-up shop, to show what the map looks like before there's telemetry. Always labelled as sample data.</summary>
internal static class SampleMap
{
    public static ServiceMap Create(TimeSpan window)
    {
        var scale = window.TotalMinutes / 60;
        TrafficStats S(long perHour, double failRate, double p95) => new((long)(perHour * scale), (long)(perHour * scale * failRate), p95);

        ServiceNode Service(string name, string host, int instances, TrafficStats now, TrafficStats before) =>
            new(name, name, ServiceKind.Service, "sample", now, before) { Host = host, Instances = instances, EnvironmentName = "sample" };
        ServiceNode Thing(string id, string name, ServiceKind kind, string type) =>
            new(id, name, kind, "sample", TrafficStats.None, TrafficStats.None) { Host = type, EnvironmentName = "sample" };
        ServiceEdge Call(string from, string to, string type, TrafficStats now, TrafficStats before, params string[] codes) =>
            new(from, to, type, "sample", now, before) { FailureCodes = codes };

        var nodes = new List<ServiceNode>
        {
            Service("web-frontend", "App Service", 3, S(42_000, 0.004, 310), S(40_000, 0.003, 290)),
            Service("orders-api", "Kubernetes", 4, S(18_000, 0.012, 420), S(17_500, 0.004, 260)),
            Service("payments-api", "Kubernetes", 2, S(6_100, 0.006, 2_350), S(5_900, 0.005, 640)),
            Service("inventory-api", "Kubernetes", 3, S(9_400, 0.16, 180), S(9_100, 0.003, 170)),
            Service("email-worker", "Function App", 1, S(0, 0, 0), S(1_200, 0.01, 900)),
            Thing("database:ordersdb", "ordersdb (shop-sql)", ServiceKind.Database, "SQL"),
            Thing("messaging:shop-bus", "shop-bus", ServiceKind.Messaging, "Azure Service Bus"),
            Thing("cache:shop-redis", "shop-redis", ServiceKind.Cache, "Redis"),
            Thing("external:api.stripe.com", "api.stripe.com", ServiceKind.External, "HTTP"),
            Thing("external:login.microsoftonline.com", "login.microsoftonline.com", ServiceKind.External, "HTTP"),
        };
        nodes[4] = nodes[4] with { Now = TrafficStats.None };

        var edges = new List<ServiceEdge>
        {
            Call("web-frontend", "orders-api", "HTTP", S(18_000, 0.012, 450), S(17_500, 0.004, 280), "500", "503"),
            Call("web-frontend", "external:login.microsoftonline.com", "HTTP", S(3_000, 0, 120), S(2_900, 0, 115)),
            Call("orders-api", "payments-api", "HTTP", S(6_100, 0.006, 2_400), S(5_900, 0.005, 660), "504"),
            Call("orders-api", "inventory-api", "HTTP", S(9_400, 0.16, 190), S(9_100, 0.003, 175), "500"),
            Call("orders-api", "database:ordersdb", "SQL", S(36_000, 0.001, 35), S(35_000, 0.001, 33)),
            Call("orders-api", "messaging:shop-bus", "Azure Service Bus", S(1_300, 0, 22), S(1_250, 0, 21)),
            Call("payments-api", "external:api.stripe.com", "HTTP", S(6_000, 0.004, 2_300), S(5_800, 0.004, 610), "429"),
            Call("inventory-api", "cache:shop-redis", "Redis", S(28_000, 0.17, 4), S(27_000, 0, 3), "RedisConnectionException"),
            Call("email-worker", "messaging:shop-bus", "Azure Service Bus", TrafficStats.None, S(1_200, 0, 30)),
        };

        return new ServiceMap(nodes, edges, window)
        {
            Sources = [new TelemetrySource("sample", "sample", "Sample data (not your services)", 0, 0)],
        };
    }
}
