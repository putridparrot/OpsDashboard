using Azure.Core;
using Azure.Monitor.Query;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Services;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// The service map from every Application Insights resource in the environment's scopes, merged; services hosted on
/// App Service / Functions are recognised from Resource Graph, Kubernetes ones from their pod names.
/// </summary>
public sealed class AzureServiceMap(ResourceGraphClient graph, TokenCredential credential, AzureScopeDiscovery discovery) : IServiceMapProvider
{
    private const int Parallel = 6;
    private readonly LogsQueryClient _logs = new(credential);

    public string Provider => ProviderNames.Azure;

    public string SourceName => AppInsightsMap.SourceName;

    public async Task<ProviderResult<ServiceMap>> GetMapAsync(IReadOnlyList<CloudScope> scopes, TimeSpan window, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        var subscriptions = ResourceGraph.SubscriptionIds(reachable);
        var componentsTask = ComponentsAsync(scopes, reachable, cancellationToken);
        var sitesTask = reachable.Count == 0 ? Task.FromResult(new Rows([])) : Table($"""
            Resources
            | where type =~ 'microsoft.web/sites'
            | where {ResourceGraph.ScopeFilter(reachable)}
            | project name, kind, id
            """, subscriptions, cancellationToken);
        var components = await componentsTask;
        var siteRows = (await sitesTask).Where(r => r.GetValueOrDefault("name") is not null)
            .GroupBy(r => r["name"]!, StringComparer.OrdinalIgnoreCase).ToList();
        var sites = siteRows.ToDictionary(g => g.Key, g => g.First().GetValueOrDefault("kind") ?? "app", StringComparer.OrdinalIgnoreCase);
        var siteIds = siteRows.ToDictionary(g => g.Key, g => g.First().GetValueOrDefault("id") ?? "", StringComparer.OrdinalIgnoreCase);

        if (components.Count == 0)
        {
            if (reachable.Count > 0)
                blindSpots.Add(NoTelemetry(subscriptions));
            return new ProviderResult<ServiceMap>(ServiceMap.Empty(window), blindSpots);
        }

        using var gate = new SemaphoreSlim(Parallel);
        var maps = await Task.WhenAll(components.Select(async component =>
        {
            var (id, name) = component;
            await gate.WaitAsync(cancellationToken);
            try
            {
                var services = Logs(id, AppInsightsMap.ServicesQuery(window), window * 2, cancellationToken);
                var calls = Logs(id, AppInsightsMap.CallsQuery(window), window * 2, cancellationToken);
                var map = AppInsightsMap.Build(id, await services, await calls, sites, window, siteIds);
                return map with
                {
                    Sources = [new TelemetrySource(Provider, id, name, map.Nodes.Sum(n => n.Now.Count + n.Before.Count), map.Edges.Sum(e => e.Now.Count + e.Before.Count))],
                    Commands = [Command(id, AppInsightsMap.ServicesQuery(window), window * 2), Command(id, AppInsightsMap.CallsQuery(window), window * 2)],
                };
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lock (blindSpots)
                    blindSpots.Add(new BlindSpot(SourceName, name, $"Couldn't read its telemetry: {ex.Message.Split('\n')[0]}"));
                return ServiceMap.Empty(window) with { Sources = [new TelemetrySource(Provider, id, name, 0, 0) { Problem = ex.Message.Split('\n')[0] }] };
            }
            finally
            {
                gate.Release();
            }
        }));

        return new ProviderResult<ServiceMap>(AppInsightsMap.Relink(ServiceMapMerge.Merge(maps, window)), blindSpots);
    }

    /// <summary>Runs one query against every Application Insights resource in the scopes; failures become blind spots.</summary>
    internal async Task<(IReadOnlyList<(string Id, string Name, Rows Rows)> Results, List<BlindSpot> BlindSpots)> QueryAllAsync(
        IReadOnlyList<CloudScope> scopes, string kql, TimeSpan range, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        var components = await ComponentsAsync(scopes, reachable, cancellationToken);

        using var gate = new SemaphoreSlim(Parallel);
        var results = await Task.WhenAll(components.Select(async c =>
        {
            var (id, name) = c;
            await gate.WaitAsync(cancellationToken);
            try
            {
                return (Id: id, Name: name, Rows: (Rows?)await Logs(id, kql, range, cancellationToken));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lock (blindSpots)
                    blindSpots.Add(new BlindSpot(SourceName, name, $"Couldn't query its telemetry: {ex.Message.Split('\n')[0]}"));
                return (Id: id, Name: name, Rows: (Rows?)null);
            }
            finally
            {
                gate.Release();
            }
        }));
        return (results.Where(r => r.Rows is not null).Select(r => (r.Id, r.Name, r.Rows!)).ToList(), blindSpots);
    }

    /// <summary>
    /// The Application Insights resources to read: the environment's chosen telemetry sources when it lists any (they
    /// may live outside its subscriptions), otherwise every one in its subscriptions and resource groups.
    /// </summary>
    private async Task<IReadOnlyList<(string Id, string Name)>> ComponentsAsync(IReadOnlyList<CloudScope> scopes, IReadOnlyList<CloudScope> reachable, CancellationToken cancellationToken)
    {
        var chosen = AzureScopes.TelemetrySources(scopes);
        if (chosen.Count > 0)
            return chosen.Select(s => (s.Id, s.Id[(s.Id.LastIndexOf('/') + 1)..])).ToList();
        if (reachable.Count == 0)
            return [];

        var rows = await Table($"""
            Resources
            | where type =~ 'microsoft.insights/components'
            | where {ResourceGraph.ScopeFilter(reachable)}
            | project id, name
            """, ResourceGraph.SubscriptionIds(reachable), cancellationToken);
        return rows.Where(r => r.GetValueOrDefault("id") is { Length: > 0 }).Select(r => (r["id"]!, r.GetValueOrDefault("name") ?? r["id"]!)).ToList();
    }

    private static BlindSpot NoTelemetry(IReadOnlyList<string> subscriptions) =>
        new(AppInsightsMap.SourceName, "services", "No Application Insights resources in these scopes, so there's no telemetry to draw from.",
            new Explanation("services.no-telemetry", "No Application Insights",
                "The services map is built from Application Insights request and dependency telemetry, and none of the environment's subscriptions or resource groups has an Application Insights resource.",
                ["If your Application Insights resources are in another subscription or a shared monitoring group, add them to the environment in Settings (they're listed under each subscription as telemetry sources).",
                 "Instrument the services with Application Insights or OpenTelemetry (Azure Monitor exporter)."],
                $"az graph query -q \"Resources | where type =~ 'microsoft.insights/components' | project name, resourceGroup, subscriptionId\" --subscriptions {string.Join(' ', subscriptions)}"));

    public async Task<ServiceDetails> GetDetailsAsync(ServiceNode node, TimeSpan window, CancellationToken cancellationToken)
    {
        if (node.Kind != ServiceKind.Service || node.Origins.Count == 0)
            return new ServiceDetails([], [], []);

        var source = node.Origins[0];
        var operationsQuery = AppInsightsMap.OperationsQuery(node.Name, window);
        var exceptionsQuery = AppInsightsMap.ExceptionsQuery(node.Name, window);
        var operations = Logs(source, operationsQuery, window, cancellationToken);
        var exceptions = Logs(source, exceptionsQuery, window, cancellationToken);
        var identity = IdentityAsync(source, node.Name, window, cancellationToken);

        var ops = (await operations).Select(r => new OperationStats(r.GetValueOrDefault("name") ?? "",
                new TrafficStats(Long(r, "requests"), Long(r, "failures"), Double(r, "p95")))
            {
                FailureCodes = AppInsightsMap.List(r.GetValueOrDefault("codes")),
                SampleFailure = r.GetValueOrDefault("sampleFailure") is { Length: > 0 } s ? s : null,
                TraceCommand = r.GetValueOrDefault("sampleFailure") is { Length: > 0 } f ? Command(source, TraceQuery(f), window) : null,
            })
            .ToList();
        var errors = (await exceptions).Select(r => new ExceptionStats(r.GetValueOrDefault("type") ?? "", r.GetValueOrDefault("outerMessage") ?? "",
                Long(r, "count"), r.GetValueOrDefault("sampleOperation"))
            {
                TraceCommand = r.GetValueOrDefault("sampleOperation") is { Length: > 0 } op ? Command(source, TraceQuery(op), window) : null,
            })
            .ToList();

        return new ServiceDetails(ops, errors,
            [Command(source, operationsQuery, window), Command(source, exceptionsQuery, window), Command(source, AppInsightsMap.InstancesQuery(node.Name, window), window)])
        {
            Identity = await identity,
        };
    }

    /// <summary>Who is sending the service's telemetry; the slower look at custom properties only for services with no proper name.</summary>
    private async Task<ServiceIdentity?> IdentityAsync(string source, string role, TimeSpan window, CancellationToken cancellationToken)
    {
        try
        {
            var instances = Logs(source, AppInsightsMap.InstancesQuery(role, window), window, cancellationToken);
            var hosts = Logs(source, AppInsightsMap.HostsQuery(role, window), window, cancellationToken);
            var clues = ServiceIdentity.IsUnnamed(role) ? Logs(source, AppInsightsMap.CluesQuery(role, window), window, cancellationToken) : Task.FromResult(new Rows([]));
            return AppInsightsMap.Identity(await instances, await hosts, await clues);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null; // the operations and exceptions still show
        }
    }

    /// <summary>The query that shows everything recorded for one operation, in order.</summary>
    public static string TraceQuery(string operationId) =>
        $"union isfuzzy=true requests, dependencies, exceptions, traces | where operation_Id == {ResourceGraph.Literal(operationId)} | project timestamp, itemType, cloud_RoleName, name, target, resultCode, success, duration, outerMessage, message | order by timestamp asc";

    internal static string Command(string appInsightsId, string kql, TimeSpan range) =>
        $"az monitor app-insights query --ids {appInsightsId} --analytics-query \"{System.Text.RegularExpressions.Regex.Replace(kql, @"\s+", " ").Trim().Replace("\"", "\\\"")}\" --offset {Math.Max(1, (int)Math.Ceiling(range.TotalHours))}h";

    private async Task<Rows> Logs(string resourceId, string kql, TimeSpan range, CancellationToken cancellationToken)
    {
        var response = await _logs.QueryResourceAsync(new ResourceIdentifier(resourceId), kql, new QueryTimeRange(range), cancellationToken: cancellationToken);
        var table = response.Value.Table;
        var columns = table.Columns.Select(c => c.Name).ToList();
        return Rows.From(columns, table.Rows.Select(row => (IReadOnlyList<string?>)Enumerable.Range(0, columns.Count).Select(i => QueryTables.Format(row[i])).ToList()));
    }

    private async Task<Rows> Table(string kql, IReadOnlyList<string> subscriptions, CancellationToken cancellationToken)
    {
        var (pages, _, _) = await graph.QueryAsync(kql, subscriptions, 1000, cancellationToken);
        var (columns, rows) = QueryTables.FromObjectRows(pages, 1000);
        return Rows.From(columns, rows);
    }

    private static long Long(IReadOnlyDictionary<string, string?> row, string column) =>
        double.TryParse(row.GetValueOrDefault(column), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? (long)d : 0;

    private static double? Double(IReadOnlyDictionary<string, string?> row, string column) =>
        double.TryParse(row.GetValueOrDefault(column), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
}
