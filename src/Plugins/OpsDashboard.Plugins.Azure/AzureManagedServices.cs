using Azure.Core;
using Azure.Monitor.Query;
using Azure.Monitor.Query.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Reads Azure Monitor metrics into "this window vs the one before" for any resource.</summary>
public sealed class AzureMetricsReader(TokenCredential credential, TimeProvider time)
{
    private readonly MetricsQueryClient _metrics = new(credential);

    internal async Task<ResourceMetrics> ReadAsync(string resourceId, IReadOnlyList<ManagedGraph.MetricSpec> specs, TimeSpan window,
        CancellationToken cancellationToken, (string Metric, string Dimension)? breakdown = null)
    {
        var now = time.GetUtcNow();
        var range = new QueryTimeRange(now - window - window, now);
        var granularity = ManagedGraph.Granularity(window);

        // One metric per call: an unsupported metric name fails only itself, not the rest.
        var windows = await Task.WhenAll(specs.Select(async spec =>
        {
            try
            {
                var options = new MetricsQueryOptions { TimeRange = range, Granularity = granularity };
                options.Aggregations.Add(spec.Aggregate switch
                {
                    ManagedGraph.Aggregate.Max => MetricAggregationType.Maximum,
                    ManagedGraph.Aggregate.Sum => MetricAggregationType.Total,
                    _ => MetricAggregationType.Average,
                });
                var result = (await _metrics.QueryResourceAsync(resourceId, [spec.Name], options, cancellationToken)).Value;
                var points = result.Metrics.SelectMany(m => m.TimeSeries).SelectMany(ts => ts.Values)
                    .Select(v => (v.TimeStamp, spec.Aggregate switch
                    {
                        ManagedGraph.Aggregate.Max => v.Maximum,
                        ManagedGraph.Aggregate.Sum => v.Total,
                        _ => v.Average,
                    }));
                return (spec.Key, Window: ManagedGraph.Window(points, now, window, spec.Aggregate, spec.Scale), Error: (Exception?)null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                return (spec.Key, Window: new MetricWindow(null, null), Error: ex);
            }
        }));

        var values = windows.ToDictionary(w => w.Key, w => w.Window);
        var split = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (breakdown is { } b)
        {
            try
            {
                var options = new MetricsQueryOptions { TimeRange = new QueryTimeRange(now - window, now), Granularity = window, Filter = $"{b.Dimension} eq '*'" };
                options.Aggregations.Add(MetricAggregationType.Total);
                var result = (await _metrics.QueryResourceAsync(resourceId, [b.Metric], options, cancellationToken)).Value;
                foreach (var series in result.Metrics.SelectMany(m => m.TimeSeries))
                {
                    var category = series.Metadata.TryGetValue(b.Dimension.ToLowerInvariant(), out var c) ? c
                        : series.Metadata.FirstOrDefault().Value ?? "Unknown";
                    split[category] = split.GetValueOrDefault(category) + series.Values.Sum(v => v.Total ?? 0);
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The breakdown is extra detail; the main metrics still show.
            }
        }
        return new ResourceMetrics(values) { Breakdown = split, Failure = ManagedGraph.Failure(windows.Select(w => w.Error).ToList()) };
    }

    internal static string Command(string resourceId, IEnumerable<ManagedGraph.MetricSpec> specs, TimeSpan window) =>
        $"az monitor metrics list --resource {resourceId} --metric {string.Join(' ', specs.Take(4).Select(s => s.Name))} --interval {Iso(ManagedGraph.Granularity(window))} --offset {Math.Max(1, (int)Math.Ceiling(window.TotalHours * 2))}h -o table";

    private static string Iso(TimeSpan t) => t.TotalHours >= 1 ? $"PT{(int)t.TotalHours}H" : $"PT{(int)t.TotalMinutes}M";
}

/// <summary>Azure Cache for Redis and Azure Managed Redis: settings from Resource Graph, metrics from Azure Monitor.</summary>
public sealed class AzureRedis(ResourceGraphClient graph, AzureScopeDiscovery discovery, AzureMetricsReader metrics) : ICacheProvider
{
    public string Provider => ProviderNames.Azure;

    public string SourceName => ManagedGraph.RedisSource;

    public async Task<ProviderResult<IReadOnlyList<CacheInstance>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        if (reachable.Count == 0)
            return new ProviderResult<IReadOnlyList<CacheInstance>>([], blindSpots);
        var (pages, _, _) = await graph.QueryAsync(ManagedGraph.RedisQuery(reachable), ResourceGraph.SubscriptionIds(reachable), 500, cancellationToken);
        return new ProviderResult<IReadOnlyList<CacheInstance>>(pages.SelectMany(ManagedGraph.ParseRedis).ToList(), blindSpots);
    }

    public Task<ResourceMetrics> MetricsAsync(CacheInstance instance, TimeSpan window, CancellationToken cancellationToken) =>
        metrics.ReadAsync(instance.Id, ManagedGraph.RedisMetrics, window, cancellationToken);

    public IReadOnlyList<string> Commands(CacheInstance instance)
    {
        var group = AzureScopes.ResourceGroupNameOf(new CloudScope(ProviderNames.Azure, Core.Model.ScopeKinds.ResourceGroup, instance.Id[..instance.Id.IndexOf("/providers/", StringComparison.OrdinalIgnoreCase)]));
        var show = instance.Source == ManagedGraph.RedisSource
            ? $"az redis show -n {instance.Name} -g {group} -o jsonc"
            : $"az redisenterprise show --cluster-name {instance.Name} -g {group} -o jsonc";
        return [show, AzureMetricsReader.Command(instance.Id, ManagedGraph.RedisMetrics, TimeSpan.FromHours(1))];
    }
}

/// <summary>Azure SignalR Service: settings from Resource Graph, metrics from Azure Monitor, negotiate traffic from Application Insights.</summary>
public sealed class AzureSignalR(ResourceGraphClient graph, AzureScopeDiscovery discovery, AzureMetricsReader metrics, AzureServiceMap telemetry) : IRealtimeProvider
{
    public string Provider => ProviderNames.Azure;

    public string SourceName => ManagedGraph.SignalRSource;

    public async Task<ProviderResult<IReadOnlyList<RealtimeService>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        if (reachable.Count == 0)
            return new ProviderResult<IReadOnlyList<RealtimeService>>([], blindSpots);
        var (pages, _, _) = await graph.QueryAsync(ManagedGraph.SignalRQuery(reachable), ResourceGraph.SubscriptionIds(reachable), 500, cancellationToken);
        return new ProviderResult<IReadOnlyList<RealtimeService>>(pages.SelectMany(ManagedGraph.ParseSignalR).ToList(), blindSpots);
    }

    public Task<ResourceMetrics> MetricsAsync(RealtimeService service, TimeSpan window, CancellationToken cancellationToken) =>
        metrics.ReadAsync(service.Id, ManagedGraph.SignalRMetrics, window, cancellationToken, ("ConnectionCloseCount", "ConnectionCloseCategory"));

    public async Task<ProviderResult<IReadOnlyList<NegotiateStats>>> NegotiateAsync(IReadOnlyList<CloudScope> scopes, TimeSpan window, CancellationToken cancellationToken)
    {
        var (results, blindSpots) = await telemetry.QueryAllAsync(scopes, ManagedGraph.NegotiateQuery(window), window * 2, cancellationToken);
        return new ProviderResult<IReadOnlyList<NegotiateStats>>(results.SelectMany(r => ManagedGraph.ParseNegotiate(r.Name, r.Rows)).ToList(), blindSpots);
    }

    public IReadOnlyList<string> Commands(RealtimeService service)
    {
        var group = service.Id.Split('/') is var parts && Array.FindIndex(parts, p => p.Equals("resourceGroups", StringComparison.OrdinalIgnoreCase)) is var i and >= 0 ? parts[i + 1] : "<resource-group>";
        return [$"az signalr show -n {service.Name} -g {group} -o jsonc", AzureMetricsReader.Command(service.Id, ManagedGraph.SignalRMetrics, TimeSpan.FromHours(1))];
    }
}

/// <summary>Entra tokens from the user's own login, for data planes such as Azure Redis (user = your object id).</summary>
public sealed class AzureDataPlaneTokens(TokenCredential credential) : IDataPlaneTokens
{
    public string Provider => ProviderNames.Azure;

    public async Task<DataPlaneToken> GetAsync(string audience, CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(new TokenRequestContext([$"{audience.TrimEnd('/')}/.default"]), cancellationToken);
        var user = TokenClaims.Read(token.Token).ObjectId
                   ?? throw new InvalidOperationException("Your Azure sign-in token has no object id to sign in to the data plane with.");
        return new DataPlaneToken(user, token.Token, token.ExpiresOn);
    }
}
