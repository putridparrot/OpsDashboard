using System.Text.Json;

namespace OpsDashboard.Plugins.Kubernetes.Snapshots;

/// <summary>Reads Gateway API HTTPRoute lists (gateway.networking.k8s.io/v1).</summary>
internal static class GatewayRoutes
{
    public static IReadOnlyList<HttpRouteInfo> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return [];

        var routes = new List<HttpRouteInfo>();
        foreach (var item in items.EnumerateArray())
        {
            var meta = item.GetProperty("metadata");
            var ns = Str(meta, "namespace") ?? "default";
            var spec = item.TryGetProperty("spec", out var s) ? s : default;

            var hostnames = Array(spec, "hostnames").Select(h => h.GetString() ?? "").Where(h => h.Length > 0).ToList();
            var gateways = Array(spec, "parentRefs").Select(p => Str(p, "name") ?? "").Where(g => g.Length > 0).ToList();

            var rules = new List<HttpRouteRule>();
            foreach (var rule in Array(spec, "rules"))
            {
                var path = Array(rule, "matches")
                    .Select(m => m.TryGetProperty("path", out var p) ? Str(p, "value") : null)
                    .FirstOrDefault(p => p is not null) ?? "/";
                var backends = Array(rule, "backendRefs")
                    .Where(b => (Str(b, "kind") ?? "Service") == "Service")
                    .Select(b => (Str(b, "namespace") ?? ns, Str(b, "name") ?? "", b.TryGetProperty("port", out var port) && port.TryGetInt32(out var n) ? n : (int?)null))
                    .ToList();
                rules.Add(new HttpRouteRule(path, backends));
            }

            routes.Add(new HttpRouteInfo(ns, Str(meta, "name") ?? "", hostnames, gateways, rules));
        }
        return routes;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];
}
