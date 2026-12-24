using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Core.Services;

public sealed record ServiceMapResult(ServiceMap Map, IReadOnlyList<BlindSpot> BlindSpots, IReadOnlyList<string> Commands, DateTimeOffset At)
{
    /// <summary>Services left off the map because they're hidden as noise.</summary>
    public IReadOnlyList<string> Hidden { get; init; } = [];
}

/// <summary>One map across every environment and cloud, merged from each cloud's service-map provider.</summary>
public sealed class ServiceMapService(IEnumerable<IServiceMapProvider> providers, ExplanationEngine explanations, TimeProvider time, SettingsService settings)
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(1);
    private readonly IReadOnlyList<IServiceMapProvider> _providers = providers.ToList();

    public bool HasProviders => _providers.Count > 0;

    public IServiceMapProvider? ProviderFor(string provider) =>
        _providers.FirstOrDefault(p => string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<string> HiddenServices => settings.Current.HiddenServices;

    /// <summary>Hides a service as known noise: off the map and out of the Services check. Local only.</summary>
    public void Hide(string name) => settings.Update(s =>
    {
        if (!s.HiddenServices.Contains(name, StringComparer.OrdinalIgnoreCase))
            s.HiddenServices.Add(name);
    });

    public void Unhide(string name) => settings.Update(s => s.HiddenServices.RemoveAll(h => h.Equals(name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The background check's latest map (hidden services left out), for the Overview.</summary>
    public ServiceMapResult? Latest { get; set; }

    /// <param name="includeHidden">Keep services hidden as noise (the page's "show hidden").</param>
    /// <exception cref="ExplainedException">Every source failed.</exception>
    public async Task<ServiceMapResult> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, TimeSpan window, CancellationToken cancellationToken, bool includeHidden = false)
    {
        var calls = environments
            .SelectMany(env => _providers.Select(p => (Env: env, Provider: p, Scopes: env.ScopesFor(p.Provider))))
            .Where(c => c.Scopes.Count > 0)
            .ToList();

        var results = await Task.WhenAll(calls.Select(async c =>
        {
            try
            {
                return (Call: c, Result: await c.Provider.GetMapAsync(c.Scopes, window, cancellationToken), Error: (Explanation?)null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                return (Call: c, Result: (Providers.ProviderResult<ServiceMap>?)null, Error: explanations.Explain(ex, "Reading application telemetry", c.Provider.Provider));
            }
        }));

        if (calls.Count > 0 && results.All(r => r.Error is not null))
            throw new ExplainedException(results[0].Error!);

        var blindSpots = new List<BlindSpot>();
        var maps = new List<ServiceMap>();
        foreach (var r in results)
        {
            if (r.Error is { } error)
            {
                blindSpots.Add(new BlindSpot(r.Call.Provider.SourceName, $"{r.Call.Env.Name} services", error.Summary, error));
                continue;
            }
            maps.Add(r.Result!.Value with
            {
                Nodes = r.Result.Value.Nodes.Select(n => n with { EnvironmentName = r.Call.Env.Name }).ToList(),
                Sources = r.Result.Value.Sources.Select(s => s with { EnvironmentName = r.Call.Env.Name }).ToList(),
            });
            blindSpots.AddRange(r.Result.BlindSpots);
        }

        var merged = ServiceMapMerge.Merge(maps, window);
        var (shown, hidden) = includeHidden ? (merged, (IReadOnlyList<string>)[]) : ServiceMapFilter.Without(merged, settings.Current.HiddenServices);
        return new ServiceMapResult(shown, blindSpots, merged.Commands, time.GetUtcNow()) { Hidden = hidden };
    }
}

/// <summary>Background check: services that are failing or have gone silent, and calls between them that are failing or slow.</summary>
public sealed class ServicesCheck(ServiceMapService services) : IMonitorTask
{
    public string Id => "core.services";

    public string Name => "Services";

    public string Description => "Compares each service's and each call's failure rate and p95 latency with the previous hour, and notices services that went silent.";

    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        if (!services.HasProviders)
            return MonitorResult.Empty;

        var result = await services.GetAsync(context.Environments, ServiceMapService.DefaultWindow, cancellationToken);
        services.Latest = result;
        return new MonitorResult(Findings(result.Map), result.BlindSpots);
    }

    internal static IReadOnlyList<FindingReport> Findings(ServiceMap map)
    {
        var findings = new List<FindingReport>();
        var names = map.Nodes.ToDictionary(n => n.Id, n => n.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var node in map.Nodes.Where(n => n.Kind == ServiceKind.Service))
        {
            var verdict = ServiceRules.Judge(node);
            if (verdict.Health is not (ServiceHealth.Failing or ServiceHealth.Silent))
                continue;
            findings.Add(new FindingReport($"service/{node.Provider}/{node.Id}",
                verdict.Health == ServiceHealth.Failing ? Severity.Error : Severity.Warning,
                verdict.Health == ServiceHealth.Failing ? $"{node.Name} is failing" : $"{node.Name} has gone silent",
                string.Join("; ", verdict.Reasons))
            {
                Provider = node.Provider,
                EnvironmentName = node.EnvironmentName,
                Explanation = Why(verdict),
                Evidence = [new EvidenceLink("Open the services map", $"services?select={Uri.EscapeDataString(node.Id)}")],
            });
        }

        foreach (var edge in map.Edges)
        {
            var verdict = ServiceRules.Judge(edge);
            if (verdict.Health is not (ServiceHealth.Failing or ServiceHealth.Degraded))
                continue;
            var from = names.GetValueOrDefault(edge.From, edge.From);
            var to = names.GetValueOrDefault(edge.To, edge.To);
            findings.Add(new FindingReport($"call/{edge.Provider}/{edge.Id}",
                verdict.Health == ServiceHealth.Failing ? Severity.Error : Severity.Warning,
                $"Calls from {from} to {to} are {(verdict.Health == ServiceHealth.Failing ? "failing" : "degraded")}",
                string.Join("; ", verdict.Reasons) + (edge.FailureCodes.Count > 0 ? $". Failures: {string.Join(", ", edge.FailureCodes)}" : ""))
            {
                Provider = edge.Provider,
                Explanation = Why(verdict),
                Evidence = [new EvidenceLink("Open the services map", $"services?select={Uri.EscapeDataString(edge.Id)}")],
            });
        }
        return findings;
    }

    private static Explanation Why(Verdict verdict) => verdict.Health switch
    {
        ServiceHealth.Silent => new("services.silent", "Gone silent",
            "It handled requests in the previous hour but none in the last hour: it may be down, scaled to zero, unreachable, or its telemetry stopped.",
            ["Check it's running (pods ready / App Service started).", "Check whether its callers are failing to reach it.", "Check its telemetry connection string didn't change."]),
        ServiceHealth.Failing => new("services.failing", "High failure rate",
            $"{string.Join("; ", verdict.Reasons)}. Compare with the previous hour: a sudden jump usually follows a deployment, a config change, or a dependency failing.",
            ["Open its top failing operations and exceptions on the Services page.", "Check what changed just before (deployments, config).", "Check the services it calls for failures too."]),
        _ => new("services.degraded", "Slower or failing more than usual",
            $"{string.Join("; ", verdict.Reasons)}.",
            ["Look at the slowest operations and the calls it makes: slowness usually comes from a dependency.", "Check for load spikes or resource limits (CPU, memory, connection pools)."]),
    };
}
