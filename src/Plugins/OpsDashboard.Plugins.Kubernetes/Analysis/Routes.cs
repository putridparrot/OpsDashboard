using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes.Analysis;

/// <param name="Problem">Why nothing serves this route; null when it's fine.</param>
public sealed record RouteRow(
    string Source, string Namespace, string Name, string Host, string Path, string Service, string Port,
    int Ready, int Total, IReadOnlyList<string> Pods, string? Problem)
{
    public string? ClassOrGateway { get; init; }
}

/// <summary>Traces Ingress and Gateway API routes to Services and the pods behind them.</summary>
public static class Routes
{
    public static IReadOnlyList<RouteRow> Build(ClusterSnapshot s)
    {
        var services = s.Services.ToDictionary(x => (x.Metadata.NamespaceProperty, x.Metadata.Name));
        var slices = s.EndpointSlices
            .Where(e => e.Metadata.Labels?.ContainsKey("kubernetes.io/service-name") == true)
            .ToLookup(e => (e.Metadata.NamespaceProperty, e.Metadata.Labels!["kubernetes.io/service-name"]));

        RouteRow Row(string source, string ns, string name, string host, string path, string service, string port, string? klass)
        {
            var endpoints = slices[(ns, service)].SelectMany(e => e.Endpoints ?? []).ToList();
            var ready = endpoints.Where(e => e.Conditions?.Ready != false).ToList();
            var pods = ready.Select(e => e.TargetRef?.Name).OfType<string>().Distinct().Order().ToList();

            string? problem = !services.ContainsKey((ns, service)) ? $"Service {service} doesn't exist"
                : endpoints.Count == 0 ? $"Service {service} selects no pods"
                : ready.Count == 0 ? "None of its pods are ready"
                : null;

            return new RouteRow(source, ns, name, host, path, service, port, ready.Count, endpoints.Count, pods, problem) { ClassOrGateway = klass };
        }

        var rows = new List<RouteRow>();
        foreach (var ingress in s.Ingresses)
        {
            var ns = ingress.Metadata.NamespaceProperty;
            var name = ingress.Metadata.Name;
            var klass = ingress.Spec?.IngressClassName;

            if (ingress.Spec?.DefaultBackend?.Service is { } fallback)
                rows.Add(Row("Ingress", ns, name, "*", "(default)", fallback.Name, Port(fallback.Port?.Number, fallback.Port?.Name), klass));

            foreach (var rule in ingress.Spec?.Rules ?? [])
            {
                foreach (var path in rule.Http?.Paths ?? [])
                {
                    if (path.Backend?.Service is not { } backend)
                        continue;
                    rows.Add(Row("Ingress", ns, name, rule.Host ?? "*", path.Path ?? "/", backend.Name,
                        Port(backend.Port?.Number, backend.Port?.Name), klass));
                }
            }
        }

        foreach (var route in s.HttpRoutes)
        {
            var hosts = route.Hostnames.Count > 0 ? route.Hostnames : ["*"];
            foreach (var host in hosts)
            {
                foreach (var rule in route.Rules)
                {
                    foreach (var (ns, service, port) in rule.Backends)
                        rows.Add(Row("HTTPRoute", ns, route.Name, host, rule.Path, service, port?.ToString() ?? "", string.Join(", ", route.Gateways)));
                }
            }
        }

        return rows.OrderBy(r => r.Problem is null).ThenBy(r => r.Host).ThenBy(r => r.Path).ToList();
    }

    private static string Port(int? number, string? name) => number?.ToString() ?? name ?? "";
}
