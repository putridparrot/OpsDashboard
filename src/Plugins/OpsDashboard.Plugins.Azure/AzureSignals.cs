using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Signals;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Azure Monitor platform metrics for Signals: the limits that cause outages when reached (database CPU and storage,
/// Cosmos DB RU, Redis memory, App Service plan CPU and memory, throttling, Key Vault capacity…). Reader is enough.
/// </summary>
public sealed class AzureMetricSignals(ResourceGraphClient graph, AzureScopeDiscovery discovery, ArmHttp http, ExplanationEngine explanations, PluginCatalog plugins) : ISignalSource
{
    private const int Parallel = 6;
    private const int MaxResources = 500;

    /// <summary>Without the metrics of parts of the plugin that are switched off.</summary>
    private readonly IReadOnlyList<MetricDefinition> _catalog = AzureMetricCatalog.For(part => plugins.IsPartOn("azure", part));

    /// <summary>Metrics a resource doesn't have (e.g. DTU on a vCore database), so they're asked for only once while the app runs.</summary>
    private readonly ConcurrentDictionary<string, bool> _absent = new(StringComparer.OrdinalIgnoreCase);

    public string Name => "Azure Monitor metrics";

    public IReadOnlyList<SignalMetric> Metrics { get; } = AzureMetricCatalog.For(part => plugins.IsPartOn("azure", part))
        .Select(m => new SignalMetric(m.SignalId, m.Title, m.Unit)
        {
            Description = $"{m.Description} {m.Reduce switch { MetricReduce.Sum => "Total", MetricReduce.Min => "Lowest", _ => "Peak" }} over the last 30 minutes, per resource.".Trim(),
            Suggestions = m.Suggestions,
        })
        .ToList();

    public async Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(Parallel);
        var result = await AzureSignalSources.PerEnvironmentAsync(this, "Azure metrics", environments, (scopes, ct) => ReadAsync(scopes, gate, ct), explanations, cancellationToken);
        return new ProviderResult<IReadOnlyList<SignalSample>>(result.Items, result.BlindSpots);
    }

    private async Task<ProviderResult<IReadOnlyList<SignalSample>>> ReadAsync(IReadOnlyList<CloudScope> scopes, SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, Name, cancellationToken);
        if (reachable.Count == 0)
            return new ProviderResult<IReadOnlyList<SignalSample>>([], blindSpots);
        var (pages, _, truncated) = await graph.QueryAsync(AzureSignalSources.MetricResourcesQuery(reachable), ResourceGraph.SubscriptionIds(reachable), MaxResources, cancellationToken);
        if (truncated)
            blindSpots.Add(new BlindSpot(Name, "some resources", $"Only the first {MaxResources} are read."));

        var work = ArmHttp.Rows(pages)
            .Select(r => (Id: AzureFind.S(r, "id"), Type: AzureFind.S(r, "type")))
            .SelectMany(r => _catalog.Where(m => m.ResourceType == r.Type).Select(m => (r.Id, Metric: m)))
            .Where(w => !_absent.ContainsKey($"{w.Id}|{w.Metric.SignalId}"));
        var failures = new ConcurrentBag<(string Subject, string Reason)>();
        var samples = await Task.WhenAll(work.Select(async w =>
        {
            await gate.WaitAsync(cancellationToken);
            var subject = AzureMetricCatalog.Subject(w.Id);
            try
            {
                var metrics = await http.GetPagedAsync(AzureMetricCatalog.Url(w.Id, w.Metric), ArmHttp.ArmScope, cancellationToken, 1);
                return AzureMetricCatalog.Reduce(metrics, w.Metric) is { } value
                    ? new SignalSample(w.Metric.SignalId, subject, value) { Provider = ProviderNames.Azure, ResourceId = w.Id, Limit = w.Metric.Limit }
                    : null;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest && ex.Message.Contains("metric", StringComparison.OrdinalIgnoreCase))
            {
                _absent[$"{w.Id}|{w.Metric.SignalId}"] = true;
                return null;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
            {
                return null; // deleted since Resource Graph last looked
            }
            catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
            {
                failures.Add((subject, ArmHttp.Reason(ex, "Reader or Monitoring Reader")));
                return null;
            }
            finally
            {
                gate.Release();
            }
        }));
        blindSpots.AddRange(AzureSignalSources.Failures(Name, failures));
        return new ProviderResult<IReadOnlyList<SignalSample>>(samples.OfType<SignalSample>().ToList(), blindSpots);
    }
}

/// <summary>Azure limits for Signals: compute and network quotas per region, and AKS node pools against their autoscaler's maximum.</summary>
public sealed class AzureLimitSignals(ResourceGraphClient graph, AzureScopeDiscovery discovery, ArmHttp http, ExplanationEngine explanations) : ISignalSource
{
    public const string Quota = "azure.quota";
    public const string NodePool = "azure.nodepool";
    private static readonly (string Provider, string Version)[] QuotaApis = [("Microsoft.Compute", "2023-07-01"), ("Microsoft.Network", "2023-09-01")];

    public string Name => "Azure limits";

    public IReadOnlyList<SignalMetric> Metrics { get; } =
    [
        new(Quota, "Azure quota used")
        {
            Description = "Compute and network quotas (vCPUs, public IPs…) per subscription and region, with the quota as the limit. Quotas with nothing used are left out.",
            Suggestions =
            [
                new("Quota nearly used up", SignalCondition.PercentOfLimitAbove, 80)
                {
                    Description = "Over 80% of a quota: scale-outs and deployments will start failing. Request an increase in the portal.", Severity = Severity.Error,
                },
                new("Quota will run out within 2 weeks", SignalCondition.ReachesLimitWithin, 14)
                {
                    Description = "At the rate use grew over the last week, the quota runs out within 14 days: time to request an increase.", WindowHours = 168,
                },
                new("Quota use jumped", SignalCondition.IncreasedByPercent, 25)
                {
                    Description = "Use of a quota up by a quarter in a day: something scaled out or was created.", WindowHours = 24, Severity = Severity.Info,
                },
            ],
        },
        new(NodePool, "AKS node pool nodes", "nodes")
        {
            Description = "Nodes per AKS node pool, with the autoscaler's maximum as the limit. Subjects are cluster/pool. Read from Azure, so it works without access to the cluster.",
            Suggestions =
            [
                new("Node pool at its maximum", SignalCondition.PercentOfLimitAbove, 99)
                {
                    Description = "The autoscaler can't add nodes, so new pods stay Pending. Raise the pool's maximum or the VM size.", Severity = Severity.Error,
                },
                new("Node pool nearly at its maximum", SignalCondition.PercentOfLimitAbove, 80)
                {
                    Description = "Over 80% of the maximum node count: little room left for a traffic spike or a rollout.",
                },
                new("Node pool will reach its maximum within 3 days", SignalCondition.ReachesLimitWithin, 3)
                {
                    Description = "At the rate it grew over the last day, the pool hits its maximum node count within 3 days.", WindowHours = 24,
                },
                new("Node pool scaled out", SignalCondition.IncreasedByPercent, 50)
                {
                    Description = "Nodes up by half within an hour: something is under load or asking for far more than usual.", Severity = Severity.Info,
                },
            ],
        },
    ];

    public async Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        // Quotas belong to a subscription: environments sharing one read it once, and the first lists it.
        var quotas = new ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<JsonElement>>>>(StringComparer.OrdinalIgnoreCase);
        var result = await AzureSignalSources.PerEnvironmentAsync(this, "Azure limits", environments, (scopes, ct) => ReadAsync(scopes, quotas, ct), explanations, cancellationToken);
        var samples = result.Items.Where(s => s.Metric != Quota).Concat(result.Items.Where(s => s.Metric == Quota).DistinctBy(s => s.Subject)).ToList();
        return new ProviderResult<IReadOnlyList<SignalSample>>(samples, result.BlindSpots);
    }

    private async Task<ProviderResult<IReadOnlyList<SignalSample>>> ReadAsync(
        IReadOnlyList<CloudScope> scopes, ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<JsonElement>>>> quotas, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, Name, cancellationToken);
        var subscriptions = ResourceGraph.SubscriptionIds(reachable);
        if (subscriptions.Count == 0)
            return new ProviderResult<IReadOnlyList<SignalSample>>([], blindSpots);
        var names = (await discovery.ListScopesAsync(null, cancellationToken)).ToDictionary(s => s.Id, s => s.DisplayName ?? s.Id, StringComparer.OrdinalIgnoreCase);

        var (poolPages, _, _) = await graph.QueryAsync(AzureSignalSources.NodePoolQuery(reachable), subscriptions, 1000, cancellationToken);
        var pools = ArmHttp.Rows(poolPages).Select(AzureSignalSources.NodePoolSample);

        var (placePages, _, _) = await graph.QueryAsync(AzureSignalSources.PlacesQuery(reachable), subscriptions, 500, cancellationToken);
        var failures = new ConcurrentBag<(string Subject, string Reason)>();
        var used = await Task.WhenAll(ArmHttp.Rows(placePages).SelectMany(p => QuotaApis.Select(async api =>
        {
            var (subscription, location) = (AzureFind.S(p, "subscriptionId"), AzureFind.S(p, "location"));
            var name = names.GetValueOrDefault(subscription, subscription);
            var url = $"https://management.azure.com/subscriptions/{subscription}/providers/{api.Provider}/locations/{location}/usages?api-version={api.Version}";
            try
            {
                var items = await quotas.GetOrAdd(url, u => new(() => http.GetPagedAsync(u, ArmHttp.ArmScope, cancellationToken))).Value;
                return items.Select(i => AzureSignalSources.QuotaSample(i, subscription, name, location)).OfType<SignalSample>().ToList();
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            {
                return []; // not a region with these quotas, or the subscription doesn't use this resource provider
            }
            catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
            {
                failures.Add(($"{api.Provider} quotas in {name} {location}", ArmHttp.Reason(ex, "Reader on the subscription")));
                return [];
            }
        })));
        blindSpots.AddRange(AzureSignalSources.Failures(Name, failures));
        return new ProviderResult<IReadOnlyList<SignalSample>>([.. pools, .. used.SelectMany(u => u)], blindSpots);
    }
}

/// <summary>What the Azure signal sources share, and their pure parts: queries and turning rows into samples.</summary>
internal static class AzureSignalSources
{
    public static Task<Gathered<SignalSample>> PerEnvironmentAsync(
        ISignalSource source, string capability, IReadOnlyList<EnvironmentDefinition> environments,
        Func<IReadOnlyList<CloudScope>, CancellationToken, Task<ProviderResult<IReadOnlyList<SignalSample>>>> read,
        ExplanationEngine explanations, CancellationToken cancellationToken) =>
        ProviderFanOut.ListAsync(environments.Where(e => e.ScopesFor(ProviderNames.Azure).Count > 0).ToList(), [source], _ => ProviderNames.Azure, s => s.Name, capability,
            (_, scopes, ct) => read(scopes, ct), (sample, env) => sample with { EnvironmentName = env.Name }, explanations, cancellationToken);

    public static string MetricResourcesQuery(IReadOnlyList<CloudScope> scopes) =>
        $"""
        resources
        | where type in~ ({string.Join(", ", AzureMetricCatalog.ResourceTypes.Select(ResourceGraph.Literal))})
        | where {ResourceGraph.ScopeFilter(scopes)}
        | where not(type =~ 'microsoft.sql/servers/databases' and name =~ 'master')
        | project id, type = tolower(type)
        | order by id asc
        """.Replace("\r", "");

    /// <summary>The regions the scopes have resources in, per subscription.</summary>
    public static string PlacesQuery(IReadOnlyList<CloudScope> scopes) =>
        $"""
        resources
        | where {ResourceGraph.ScopeFilter(scopes)}
        | where isnotempty(location) and location != 'global'
        | distinct subscriptionId, location
        """.Replace("\r", "");

    public static string NodePoolQuery(IReadOnlyList<CloudScope> scopes) =>
        $"""
        resources
        | where type =~ '{ResourceGraph.ClusterType}'
        | where {ResourceGraph.ScopeFilter(scopes)}
        | mv-expand pool = properties.agentPoolProfiles
        | project id, name, pool = tostring(pool.name), nodes = toint(pool['count']), autoscale = tobool(pool.enableAutoScaling), maxNodes = toint(pool.maxCount)
        """.Replace("\r", "");

    public static SignalSample NodePoolSample(JsonElement row) =>
        new(AzureLimitSignals.NodePool, $"{AzureFind.S(row, "name")}/{AzureFind.S(row, "pool")}", Number(row, "nodes"))
        {
            Provider = ProviderNames.Azure,
            ResourceId = AzureFind.S(row, "id"),
            Limit = row.TryGetProperty("autoscale", out var a) && a.ValueKind == JsonValueKind.True && Number(row, "maxNodes") is > 0 and var max ? max : null,
        };

    /// <summary>One item of a usages list; null when nothing is used or there's no quota.</summary>
    public static SignalSample? QuotaSample(JsonElement item, string subscriptionId, string subscription, string location)
    {
        var (used, limit) = (Number(item, "currentValue"), Number(item, "limit"));
        if (used <= 0 || limit <= 0 || !item.TryGetProperty("name", out var name))
            return null;
        var title = AzureFind.S(name, "localizedValue") is { Length: > 0 } l ? l : AzureFind.S(name, "value");
        return new SignalSample(AzureLimitSignals.Quota, $"{subscription}/{location}/{title}", used)
        {
            Provider = ProviderNames.Azure, ResourceId = $"/subscriptions/{subscriptionId}", Limit = limit,
        };
    }

    /// <summary>One blind spot per reason, so missing one role isn't listed once per resource.</summary>
    public static IEnumerable<BlindSpot> Failures(string source, IEnumerable<(string Subject, string Reason)> failures) =>
        failures.GroupBy(f => f.Reason).Select(g =>
        {
            var subjects = g.Select(f => f.Subject).Distinct().Order().ToList();
            return new BlindSpot(source, string.Join(", ", subjects.Take(3)) + (subjects.Count > 3 ? $" and {subjects.Count - 3} more" : ""), g.Key);
        });

    private static double Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}
