using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Services;

namespace OpsDashboard.Plugins.Azure;

/// <summary>A query result as rows of column → text value.</summary>
internal sealed class Rows(IReadOnlyList<IReadOnlyDictionary<string, string?>> rows) : List<IReadOnlyDictionary<string, string?>>(rows)
{
    public static Rows From(IReadOnlyList<string> columns, IEnumerable<IReadOnlyList<string?>> values) =>
        new(values.Select(v => (IReadOnlyDictionary<string, string?>)columns.Select((c, i) => (c, v[i])).ToDictionary(x => x.c, x => x.Item2)).ToList());
}

/// <summary>
/// Builds the service map from Application Insights: services from <c>requests</c>, calls from <c>dependencies</c>.
/// A call's target service comes from Application Insights' own correlation (the request whose parent is the call),
/// or else from the target host name. Pure, so it's unit tested.
/// </summary>
internal static partial class AppInsightsMap
{
    public const string SourceName = "Application Insights";

    private static string Minutes(TimeSpan window) => $"{Math.Max(1, (int)window.TotalMinutes)}m";

    /// <summary>Telemetry with no cloud_RoleName is still traffic: it's shown under <see cref="ServiceIdentity.NoName"/> rather than dropped.</summary>
    public static string RoleName(string? role) => string.IsNullOrEmpty(role) ? ServiceIdentity.NoName : role;

    /// <summary>The cloud_RoleName to filter on for a service on the map.</summary>
    public static string RoleLiteral(string service) => ResourceGraph.Literal(service == ServiceIdentity.NoName ? "" : service);

    public static string ServicesQuery(TimeSpan window) => $"""
        let w = {Minutes(window)};
        requests
        | where timestamp > ago(2 * w)
        | extend window = iff(timestamp > ago(w), 'now', 'before')
        | summarize requests = count(), failures = countif(success == false), p95 = percentile(duration, 95),
            instances = dcount(cloud_RoleInstance), sampleInstance = take_any(cloud_RoleInstance) by role = cloud_RoleName, window
        """.Replace("\r", "");

    public static string CallsQuery(TimeSpan window) => $"""
        let w = {Minutes(window)};
        let callees = requests
            | where timestamp > ago(2 * w)
            | project parent = operation_ParentId, callee = cloud_RoleName
            | distinct parent, callee;
        dependencies
        | where timestamp > ago(2 * w) and type != 'InProc'
        | extend window = iff(timestamp > ago(w), 'now', 'before')
        | join kind=leftouter callees on $left.id == $right.parent
        | summarize calls = count(), failures = countif(success == false), p95 = percentile(duration, 95),
            codes = make_set_if(resultCode, success == false, 5), sampleFailure = take_anyif(operation_Id, success == false)
            by source = cloud_RoleName, callee, target, type, window
        """.Replace("\r", "");

    public static string OperationsQuery(string role, TimeSpan window) => $"""
        requests
        | where timestamp > ago({Minutes(window)}) and cloud_RoleName == {RoleLiteral(role)}
        | summarize requests = count(), failures = countif(success == false), p95 = percentile(duration, 95),
            codes = make_set_if(resultCode, success == false, 5), sampleFailure = take_anyif(operation_Id, success == false) by name
        | order by failures desc, requests desc
        | take 15
        """.Replace("\r", "");

    public static string ExceptionsQuery(string role, TimeSpan window) => $"""
        exceptions
        | where timestamp > ago({Minutes(window)}) and cloud_RoleName == {RoleLiteral(role)}
        | summarize count = count(), sampleOperation = take_any(operation_Id) by type, outerMessage
        | order by count desc
        | take 10
        """.Replace("\r", "");

    /// <summary>The machines, pods or instances sending the service's telemetry, with their SDK and app versions.</summary>
    public static string InstancesQuery(string role, TimeSpan window) => $"""
        union isfuzzy=true requests, dependencies, traces, exceptions
        | where timestamp > ago({Minutes(window)}) and cloud_RoleName == {RoleLiteral(role)}
        | summarize items = count(), lastSeen = max(timestamp), versions = make_set(application_Version, 3), sdks = make_set(sdkVersion, 3) by cloud_RoleInstance
        | top 10 by items desc
        """.Replace("\r", "");

    // The only characters Kubernetes uses in generated names: no vowels, so words like "laptop" don't match.
    private const string Generated = "[bcdfghjklmnpqrstvwxz2456789]";

    /// <summary>Kubernetes deployment pods and Container Apps replicas, e.g. orders-7d9f8c6b5d-x2kqp or shop--0000012-6c8d9f7b5-x2kqp.</summary>
    public const string ReplicaPattern = $"^[a-z0-9][-a-z0-9]*-{Generated}{{6,10}}-{Generated}{{5}}$";

    /// <summary>The end of a stateful set, daemon set or job pod's name. Too loose on its own: only for instances named after their service.</summary>
    public const string PodSuffixPattern = $"-([0-9]+|{Generated}{{5}})$";

    /// <summary>KQL: the instance is a container in a cluster, where requests on localhost are health probes or sidecars.</summary>
    public const string IsContainer =
        $"(cloud_RoleInstance matches regex @'{ReplicaPattern}' or (isnotempty(cloud_RoleName) " +
        $"and cloud_RoleInstance startswith strcat(cloud_RoleName, '-') and cloud_RoleInstance matches regex @'{PodSuffixPattern}'))";

    /// <summary>KQL: the request's <c>host</c> column is localhost or a loopback address.</summary>
    public const string IsLocalHost = "(host =~ 'localhost' or host startswith '127.' or host in ('::1', '[::1]', '0.0.0.0'))";

    /// <summary>
    /// The host names the service is called on. Containers' own localhost requests are left out, so localhost here
    /// means someone's own machine.
    /// </summary>
    public static string HostsQuery(string role, TimeSpan window) => $"""
        requests
        | where timestamp > ago({Minutes(window)}) and cloud_RoleName == {RoleLiteral(role)}
        | extend host = tostring(parse_url(url).Host)
        | where isnotempty(host) and not({IsLocalHost} and {IsContainer})
        | summarize requests = count() by host
        | top 10 by requests desc
        """.Replace("\r", "");

    /// <summary>Telling custom properties (Kubernetes, host, process, OpenTelemetry resource…) for a service with no proper name.</summary>
    public static string CluesQuery(string role, TimeSpan window) => $"""
        union isfuzzy=true requests, dependencies, traces
        | where timestamp > ago({Minutes(window)}) and cloud_RoleName == {RoleLiteral(role)}
        | take 2000
        | mv-expand key = bag_keys(customDimensions) to typeof(string)
        | where key matches regex @"(?i)(k8s|kubernetes|pod|namespace|container|host|machine|process|service\.|deployment|assembly|application|entry|executable|cloud\.|telemetry\.sdk|os\.)"
        | summarize values = strcat_array(make_set(tostring(customDimensions[key]), 5), ", ") by key
        | order by key asc
        | take 30
        """.Replace("\r", "");

    public static ServiceIdentity Identity(Rows instances, Rows hosts, Rows clues) => new(
        instances.Select(r => new ServiceInstance(r.GetValueOrDefault("cloud_RoleInstance") ?? "", Long(r, "items"),
                DateTimeOffset.TryParse(r.GetValueOrDefault("lastSeen"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var last) ? last : null)
            {
                Versions = List(r.GetValueOrDefault("versions")),
                Sdks = List(r.GetValueOrDefault("sdks")),
            })
            .OrderByDescending(i => i.Items)
            .ToList(),
        hosts.Select(r => (r.GetValueOrDefault("host") ?? "", Long(r, "requests"))).Where(h => h.Item1.Length > 0).OrderByDescending(h => h.Item2).ToList(),
        clues.Select(r => (r.GetValueOrDefault("key") ?? "", r.GetValueOrDefault("values") ?? "")).Where(c => c.Item1.Length > 0).DistinctBy(c => c.Item1).ToList());

    /// <param name="sites">App Service / Function App names → kind, to say where services run.</param>
    /// <param name="siteIds">App Service / Function App names → resource ids, for portal links.</param>
    public static ServiceMap Build(string sourceId, Rows services, Rows calls, IReadOnlyDictionary<string, string> sites, TimeSpan window,
        IReadOnlyDictionary<string, string>? siteIds = null)
    {
        var nodes = new Dictionary<string, ServiceNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var role in services.Where(r => r.ContainsKey("role")).GroupBy(r => RoleName(r["role"]), StringComparer.OrdinalIgnoreCase))
        {
            var now = role.FirstOrDefault(r => r.GetValueOrDefault("window") == "now");
            var before = role.FirstOrDefault(r => r.GetValueOrDefault("window") == "before");
            var instance = (now ?? before)?.GetValueOrDefault("sampleInstance");
            nodes[role.Key] = new ServiceNode(role.Key, role.Key, ServiceKind.Service, ProviderNames.Azure,
                Stats(now, "requests"), Stats(before, "requests"))
            {
                Host = HostOf(role.Key, instance, sites),
                ResourceId = SiteOf(role.Key, sites) is { } site ? siteIds?.GetValueOrDefault(site) : null,
                Instances = (int)Long(now ?? before, "instances"),
                Origins = [sourceId],
            };
        }

        var edges = new Dictionary<string, ServiceEdge>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in calls)
        {
            var source = RoleName(row.GetValueOrDefault("source"));
            var type = row.GetValueOrDefault("type") ?? "";
            var target = row.GetValueOrDefault("target") ?? "";
            if (type.Equals("InProc", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!nodes.ContainsKey(source))
                nodes[source] = new ServiceNode(source, source, ServiceKind.Service, ProviderNames.Azure, TrafficStats.None, TrafficStats.None) { Origins = [sourceId] };

            string to;
            if (row.GetValueOrDefault("callee") is { Length: > 0 } callee)
            {
                to = callee;
                if (!nodes.ContainsKey(callee))
                    nodes[callee] = new ServiceNode(callee, callee, ServiceKind.Service, ProviderNames.Azure, TrafficStats.None, TrafficStats.None) { Origins = [sourceId] };
            }
            else if (ResolveService(target, nodes.Values.Where(n => n.Kind == ServiceKind.Service).Select(n => n.Id)) is { } known)
            {
                to = known;
            }
            else
            {
                var (kind, name) = Classify(type, target);
                to = $"{kind}:{name}".ToLowerInvariant();
                if (!nodes.ContainsKey(to))
                    nodes[to] = new ServiceNode(to, name, kind, ProviderNames.Azure, TrafficStats.None, TrafficStats.None) { Host = type, Origins = [sourceId] };
            }

            var label = EdgeType(type);
            var key = $"{source}→{to}|{label}";
            var isNow = row.GetValueOrDefault("window") == "now";
            var stats = Stats(row, "calls");
            var existing = edges.GetValueOrDefault(key) ?? new ServiceEdge(source, to, label, ProviderNames.Azure, TrafficStats.None, TrafficStats.None) { Origins = [sourceId] };
            edges[key] = existing with
            {
                Now = isNow ? ServiceMapMerge.Add(existing.Now, stats) : existing.Now,
                Before = isNow ? existing.Before : ServiceMapMerge.Add(existing.Before, stats),
                FailureCodes = existing.FailureCodes.Concat(isNow ? List(row.GetValueOrDefault("codes")) : []).Distinct().Take(8).ToList(),
                SampleFailure = existing.SampleFailure ?? (isNow && row.GetValueOrDefault("sampleFailure") is { Length: > 0 } sample ? sample : null),
                TraceCommand = existing.TraceCommand ?? (isNow && row.GetValueOrDefault("sampleFailure") is { Length: > 0 } failed ? AzureServiceMap.Command(sourceId, AzureServiceMap.TraceQuery(failed), window * 2) : null),
            };
        }

        return new ServiceMap(nodes.Values.ToList(), edges.Values.ToList(), window);
    }

    /// <summary>
    /// After merging several Application Insights resources: a call to an "external" HTTP host that is in fact one
    /// of the services (seen in another resource) is pointed at that service instead.
    /// </summary>
    public static ServiceMap Relink(ServiceMap map)
    {
        var services = map.Nodes.Where(n => n.Kind == ServiceKind.Service).Select(n => n.Id).ToList();
        var remap = map.Nodes
            .Where(n => n.Kind == ServiceKind.External && ResolveService(n.Name, services) is not null)
            .ToDictionary(n => n.Id, n => ResolveService(n.Name, services)!, StringComparer.OrdinalIgnoreCase);
        if (remap.Count == 0)
            return map;

        var edges = map.Edges
            .Select(e => remap.TryGetValue(e.To, out var to) ? e with { To = to } : e)
            .Where(e => !e.From.Equals(e.To, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var relinked = map with { Nodes = map.Nodes.Where(n => !remap.ContainsKey(n.Id)).ToList(), Edges = edges };
        return ServiceMapMerge.Merge([relinked], map.Window);
    }

    /// <summary>"App Service", "Function App" or "Kubernetes" when it can be told; null otherwise.</summary>
    /// <summary>The App Service / Function App a role name belongs to, if any.</summary>
    public static string? SiteOf(string role, IReadOnlyDictionary<string, string> sites) =>
        sites.Keys.FirstOrDefault(s => role.Equals(s, StringComparison.OrdinalIgnoreCase))
        ?? sites.Keys.FirstOrDefault(s => role.StartsWith(s + "-", StringComparison.OrdinalIgnoreCase) || role.StartsWith(s + "/", StringComparison.OrdinalIgnoreCase));

    public static string? HostOf(string role, string? sampleInstance, IReadOnlyDictionary<string, string> sites)
    {
        if (SiteOf(role, sites) is { } site)
            return sites[site].Contains("functionapp", StringComparison.OrdinalIgnoreCase) ? "Function App" : "App Service";
        if (sampleInstance is { } instance && (PodName().IsMatch(instance) || StatefulPodName().IsMatch(instance) && instance.StartsWith(role, StringComparison.OrdinalIgnoreCase)))
            return "Kubernetes";
        return null;
    }

    /// <summary>A call target host that is one of the known services, e.g. "orders-api.shop.svc.cluster.local:8080" → orders-api.</summary>
    public static string? ResolveService(string target, IEnumerable<string> services)
    {
        var host = target.Split('|')[0].Trim();
        if (Uri.TryCreate(host.Contains("://") ? host : "http://" + host, UriKind.Absolute, out var uri))
            host = uri.Host;
        var label = host.Split('.')[0];
        var known = services.ToList();
        return known.FirstOrDefault(s => s.Equals(host, StringComparison.OrdinalIgnoreCase))
               ?? known.FirstOrDefault(s => s.Equals(label, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What kind of thing a dependency target is, and a short name for it.</summary>
    public static (ServiceKind Kind, string Name) Classify(string type, string target)
    {
        var host = target.Split('|')[0].Trim();
        var database = target.Contains('|') ? target[(target.IndexOf('|') + 1)..].Trim() : null;
        var shortHost = host.Split(':')[0];

        bool Is(params string[] words) => words.Any(w => type.Contains(w, StringComparison.OrdinalIgnoreCase));
        return true switch
        {
            _ when Is("SQL", "MySQL", "PostgreSQL", "Postgres") => (ServiceKind.Database, database is { Length: > 0 } ? $"{database} ({shortHost.Split('.')[0]})" : shortHost),
            _ when Is("DocumentDB", "Cosmos", "MongoDB") => (ServiceKind.Database, shortHost.Split('.')[0]),
            _ when Is("Redis") => (ServiceKind.Cache, shortHost.Split('.')[0]),
            _ when Is("Service Bus", "Event Hubs", "EventHub", "Kafka", "RabbitMQ") => (ServiceKind.Messaging, shortHost.Split('.')[0]),
            _ when Is("blob", "table", "queue", "storage", "Azure Files") => (ServiceKind.Storage, shortHost.Split('.')[0]),
            _ => (ServiceKind.External, shortHost.Length > 0 ? shortHost : type),
        };
    }

    private static string EdgeType(string type) =>
        type.StartsWith("Http", StringComparison.OrdinalIgnoreCase) ? "HTTP" : type;

    private static TrafficStats Stats(IReadOnlyDictionary<string, string?>? row, string countColumn) =>
        row is null ? TrafficStats.None : new TrafficStats(Long(row, countColumn), Long(row, "failures"), Double(row, "p95"));

    private static long Long(IReadOnlyDictionary<string, string?>? row, string column) =>
        row?.GetValueOrDefault(column) is { } s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (long)d : 0;

    private static double? Double(IReadOnlyDictionary<string, string?> row, string column) =>
        row.GetValueOrDefault(column) is { } s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>A JSON array cell (from make_set) as strings.</summary>
    public static IReadOnlyList<string> List(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith('['))
            return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText()).Where(s => s.Length > 0).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Deployment pods: name-replicasethash-podsuffix, e.g. orders-api-7d9f8c6b5d-x2kqp.</summary>
    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?-[a-z0-9]{6,10}-[a-z0-9]{5}$")]
    private static partial Regex PodName();

    /// <summary>Stateful set pods: name-ordinal, e.g. orders-db-0.</summary>
    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?-[0-9]+$")]
    private static partial Regex StatefulPodName();
}
