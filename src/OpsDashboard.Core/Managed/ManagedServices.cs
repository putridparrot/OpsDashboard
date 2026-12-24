using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Managed;

public sealed record CacheView(CacheInstance Cache, ResourceMetrics Metrics, IReadOnlyList<ManagedProblem> Problems)
{
    public Severity? Worst => Problems.Count == 0 ? null : Problems.Max(p => p.Severity);
}

public sealed record RealtimeView(RealtimeService Service, ResourceMetrics Metrics, IReadOnlyList<ManagedProblem> Problems)
{
    public Severity? Worst => Problems.Count == 0 ? null : Problems.Max(p => p.Severity);
}

public sealed record ManagedResult<T>(IReadOnlyList<T> Items, IReadOnlyList<BlindSpot> BlindSpots, DateTimeOffset At);

/// <summary>Caches and real-time services across environments and clouds, with their metrics and problems.</summary>
public sealed class ManagedServicesService(
    IEnumerable<ICacheProvider> caches, IEnumerable<IRealtimeProvider> realtime, ExplanationEngine explanations, TimeProvider time)
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(1);
    private readonly IReadOnlyList<ICacheProvider> _caches = caches.ToList();
    private readonly IReadOnlyList<IRealtimeProvider> _realtime = realtime.ToList();

    public bool HasCacheProviders => _caches.Count > 0;
    public bool HasRealtimeProviders => _realtime.Count > 0;

    /// <summary>The background check's latest results, for the Overview.</summary>
    public ManagedResult<CacheView>? LatestCaches { get; set; }
    public ManagedResult<RealtimeView>? LatestRealtime { get; set; }

    public ICacheProvider? CacheProvider(string provider) => _caches.FirstOrDefault(p => Same(p.Provider, provider));
    public IRealtimeProvider? RealtimeProvider(string provider) => _realtime.FirstOrDefault(p => Same(p.Provider, provider));

    public Task<ManagedResult<CacheView>> CachesAsync(IReadOnlyList<EnvironmentDefinition> environments, TimeSpan window, CancellationToken cancellationToken) =>
        GatherAsync(environments, _caches, p => p.Provider, p => p.SourceName,
            (p, scopes, ct) => p.ListAsync(scopes, ct), (env, cache) => NamePatterns.Allows(env.CacheNames, cache.Name),
            async (p, cache, env, ct) =>
            {
                var item = cache with { EnvironmentName = env };
                var metrics = await SafeMetrics(() => p.MetricsAsync(item, window, ct), ct);
                return new CacheView(item, metrics, CacheRules.Judge(item, metrics));
            },
            c => c.Id, v => (v.Cache.Name, v.Metrics.Failure), cancellationToken);

    public Task<ManagedResult<RealtimeView>> RealtimeAsync(IReadOnlyList<EnvironmentDefinition> environments, TimeSpan window, CancellationToken cancellationToken) =>
        GatherAsync(environments, _realtime, p => p.Provider, p => p.SourceName,
            (p, scopes, ct) => p.ListAsync(scopes, ct), (env, service) => NamePatterns.Allows(env.RealtimeNames, service.Name),
            async (p, service, env, ct) =>
            {
                var item = service with { EnvironmentName = env };
                var metrics = await SafeMetrics(() => p.MetricsAsync(item, window, ct), ct);
                return new RealtimeView(item, metrics, RealtimeRules.Judge(item, metrics));
            },
            s => s.Id, v => (v.Service.Name, v.Metrics.Failure), cancellationToken);

    /// <summary>Negotiate traffic per hub across environments (self-hosted and service-backed SignalR).</summary>
    public async Task<ManagedResult<NegotiateStats>> NegotiateAsync(IReadOnlyList<EnvironmentDefinition> environments, TimeSpan window, CancellationToken cancellationToken)
    {
        var blindSpots = new List<BlindSpot>();
        var all = new List<NegotiateStats>();
        foreach (var env in environments)
        {
            foreach (var provider in _realtime)
            {
                var scopes = env.ScopesFor(provider.Provider);
                if (scopes.Count == 0)
                    continue;
                try
                {
                    var result = await provider.NegotiateAsync(scopes, window, cancellationToken);
                    all.AddRange(result.Value);
                    blindSpots.AddRange(result.BlindSpots);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    var why = explanations.Explain(ex, "Reading negotiate telemetry", provider.Provider);
                    blindSpots.Add(new BlindSpot(provider.SourceName, $"{env.Name} negotiate telemetry", why.Summary, why));
                }
            }
        }
        var merged = all.GroupBy(n => (n.Service, n.Hub), (k, g) => g.Aggregate((a, b) => a with
        {
            Now = Services.ServiceMapMerge.Add(a.Now, b.Now),
            Before = Services.ServiceMapMerge.Add(a.Before, b.Before),
            FailureCodes = a.FailureCodes.Concat(b.FailureCodes).Distinct().ToList(),
        })).ToList();
        return new ManagedResult<NegotiateStats>(merged, blindSpots, time.GetUtcNow());
    }

    private async Task<ManagedResult<TView>> GatherAsync<TProvider, TItem, TView>(
        IReadOnlyList<EnvironmentDefinition> environments, IReadOnlyList<TProvider> providers,
        Func<TProvider, string> providerName, Func<TProvider, string> sourceName,
        Func<TProvider, IReadOnlyList<CloudScope>, CancellationToken, Task<ProviderResult<IReadOnlyList<TItem>>>> list,
        Func<EnvironmentDefinition, TItem, bool> wanted,
        Func<TProvider, TItem, string, CancellationToken, Task<TView>> view,
        Func<TItem, string> id, Func<TView, (string Name, Exception? Failure)> metrics, CancellationToken cancellationToken)
    {
        var blindSpots = new List<BlindSpot>();
        var found = new Dictionary<string, (TProvider Provider, TItem Item, string Env)>(StringComparer.OrdinalIgnoreCase);
        foreach (var env in environments)
        {
            foreach (var provider in providers)
            {
                var scopes = env.ScopesFor(providerName(provider));
                if (scopes.Count == 0)
                    continue;
                try
                {
                    var result = await list(provider, scopes, cancellationToken);
                    blindSpots.AddRange(result.BlindSpots);
                    // The environment's name limits apply before any metrics are read, so what's left out costs nothing.
                    foreach (var item in result.Value.Where(i => wanted(env, i)))
                        found.TryAdd(id(item), (provider, item, env.Name));
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    var why = explanations.Explain(ex, $"Listing {sourceName(provider)}", providerName(provider));
                    blindSpots.Add(new BlindSpot(sourceName(provider), env.Name, why.Summary, why));
                }
            }
        }

        var items = found.Values.ToList();
        var views = await Task.WhenAll(items.Select(f => view(f.Provider, f.Item, f.Env, cancellationToken)));

        // One blind spot per environment and reason, not per item. Naming the environment keeps its findings open meanwhile.
        blindSpots.AddRange(items.Zip(views, (f, v) => (f.Provider, f.Env, Metrics: metrics(v)))
            .Where(x => x.Metrics.Failure is not null)
            .Select(x => (Source: sourceName(x.Provider), x.Env, x.Metrics.Name,
                Why: explanations.Explain(x.Metrics.Failure!, "Reading metrics", providerName(x.Provider), x.Metrics.Name)))
            .GroupBy(x => (x.Source, x.Env, x.Why.RuleId))
            .Select(g => new BlindSpot(g.Key.Source, $"{g.Key.Env}: metrics", $"{g.First().Why.Summary} ({Names(g.Select(x => x.Name).ToList())})", g.First().Why)));
        return new ManagedResult<TView>(views, blindSpots, time.GetUtcNow());
    }

    private static string Names(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");

    /// <summary>Metrics are best-effort: a cache still shows (with config problems) if they can't be read, and that's a blind spot.</summary>
    private static async Task<ResourceMetrics> SafeMetrics(Func<Task<ResourceMetrics>> read, CancellationToken cancellationToken)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) // a timeout is a cancellation too, but not ours
        {
            return ResourceMetrics.None with { Failure = ex };
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Background check: problems with caches and real-time services raised as findings.</summary>
public sealed class ManagedServicesCheck(ManagedServicesService managed) : IMonitorTask
{
    public string Id => "core.caches-realtime";

    public string Name => "Caches and real-time";

    public string Description => "Memory, load, evictions, connections and risky settings of Redis caches; quota, load and abnormal disconnects of SignalR services.";

    public TimeSpan Interval => TimeSpan.FromMinutes(10);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var findings = new List<FindingReport>();
        var blindSpots = new List<BlindSpot>();

        if (managed.HasCacheProviders)
        {
            var caches = await managed.CachesAsync(context.Environments, ManagedServicesService.DefaultWindow, cancellationToken);
            managed.LatestCaches = caches;
            blindSpots.AddRange(caches.BlindSpots);
            findings.AddRange(caches.Items.SelectMany(v => v.Problems.Where(p => p.Severity >= Severity.Warning)
                .Select(p => Report(v.Cache.Provider, v.Cache.Id, v.Cache.EnvironmentName, p, $"redis?select={Uri.EscapeDataString(v.Cache.Id)}"))));
        }

        if (managed.HasRealtimeProviders)
        {
            var services = await managed.RealtimeAsync(context.Environments, ManagedServicesService.DefaultWindow, cancellationToken);
            managed.LatestRealtime = services;
            blindSpots.AddRange(services.BlindSpots);
            findings.AddRange(services.Items.SelectMany(v => v.Problems.Where(p => p.Severity >= Severity.Warning)
                .Select(p => Report(v.Service.Provider, v.Service.Id, v.Service.EnvironmentName, p, $"signalr?select={Uri.EscapeDataString(v.Service.Id)}"))));
        }

        return new MonitorResult(findings, blindSpots);
    }

    private static FindingReport Report(string provider, string id, string? env, ManagedProblem p, string link) =>
        new($"{provider}/{id}/{p.Key}", p.Severity, p.Title, p.Why.LikelyCause)
        {
            Provider = provider,
            ResourceId = id,
            EnvironmentName = env,
            Explanation = p.Why,
            Evidence = [new EvidenceLink("Open its page", link)],
        };
}
