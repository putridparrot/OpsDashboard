using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Health;

public sealed record HealthOverview(
    IReadOnlyList<HealthEvent> Events,
    IReadOnlyList<ResourceHealthStatus> Resources,
    IReadOnlyList<BlindSpot> BlindSpots,
    IReadOnlyList<string> Commands,
    DateTimeOffset At);

/// <summary>Provider status across environments. Keeps the latest result so the Overview can show it at once.</summary>
public sealed class ServiceHealthService(IEnumerable<IServiceHealthProvider> providers, ExplanationEngine explanations, TimeProvider time)
{
    public static readonly TimeSpan History = TimeSpan.FromDays(30);
    private readonly IReadOnlyList<IServiceHealthProvider> _providers = providers.ToList();

    public bool HasProviders => _providers.Count > 0;

    /// <summary>The last result for all environments (from the background check or a page refresh).</summary>
    public HealthOverview? Latest { get; private set; }

    public event Action? Changed;

    /// <summary>Open incidents that may be behind an error, from what was already read: no calls are made.</summary>
    /// <inheritdoc cref="IncidentRules.Related"/>
    public IReadOnlyList<RelatedIncident> Related(ErrorDiagnosis diagnosis, Func<Dependency, string?>? locations = null, DateTimeOffset? errorAt = null)
    {
        var own = _providers.Select(p => (p.SourceName, Events: p.LastRead)).Where(p => p.Events is not null).ToList();
        var others = Latest is { } latest
            ? latest.Events.Where(e => own.All(p => p.SourceName != e.Source)).Select(e => new KnownEvent(e, Followed: true, latest.At))
            : [];
        return IncidentRules.Related(diagnosis, own.SelectMany(p => p.Events!).Concat(others), locations, errorAt);
    }

    /// <param name="provider">Only this provider (e.g. "azure" for the Azure status page), or all.</param>
    /// <exception cref="ExplainedException">Every source failed.</exception>
    public async Task<HealthOverview> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken, string? provider = null, bool remember = false)
    {
        var blindSpots = new List<BlindSpot>();
        var calls = new List<(EnvironmentDefinition? Env, IServiceHealthProvider Provider, IReadOnlyList<CloudScope> Scopes)>();
        var asked = _providers.Where(p => provider is null || string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase)).ToList();
        calls.AddRange(asked.Where(p => !p.NeedsScopes).Select(p => ((EnvironmentDefinition?)null, p, (IReadOnlyList<CloudScope>)[])));
        foreach (var env in environments)
        {
            foreach (var p in asked.Where(p => p.NeedsScopes))
            {
                var scopes = env.ScopesFor(p.Provider);
                if (scopes.Count > 0)
                    calls.Add((env, p, scopes));
            }
        }

        var results = await Task.WhenAll(calls.Select(async c =>
        {
            try
            {
                var events = c.Provider.ListEventsAsync(c.Scopes, History, cancellationToken);
                var resources = c.Provider.ListUnhealthyResourcesAsync(c.Scopes, cancellationToken);
                return (Call: c, Events: await events, Resources: await resources, Error: (Explanation?)null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                return (Call: c, Events: (ProviderResult<IReadOnlyList<HealthEvent>>?)null, Resources: (ProviderResult<IReadOnlyList<ResourceHealthStatus>>?)null,
                    Error: explanations.Explain(ex, "Reading provider health", c.Provider.Provider));
            }
        }));

        if (calls.Count > 0 && results.All(r => r.Error is not null))
            throw new ExplainedException(results[0].Error!);

        var events = new List<HealthEvent>();
        var resources = new List<ResourceHealthStatus>();
        foreach (var r in results)
        {
            if (r.Error is { } error)
            {
                blindSpots.Add(new BlindSpot(r.Call.Provider.SourceName, r.Call.Env is { } env ? $"{env.Name} health" : "public status", error.Summary, error));
                continue;
            }
            events.AddRange(r.Events!.Value.Select(e => e with { EnvironmentName = r.Call.Env?.Name }));
            resources.AddRange(r.Resources!.Value.Select(x => x with { EnvironmentName = r.Call.Env?.Name }));
            blindSpots.AddRange(r.Events.BlindSpots.Concat(r.Resources.BlindSpots));
        }

        // The same event can reach several environments that share a subscription: show it once.
        var overview = new HealthOverview(
            events.GroupBy(e => (e.Provider, e.Id)).Select(Merge).OrderByDescending(e => e.LastUpdated).ToList(),
            resources.GroupBy(x => (x.Provider, x.ResourceId.ToLowerInvariant())).Select(g => g.First()).ToList(),
            blindSpots,
            calls.SelectMany(c => c.Provider.DescribeCommands(c.Scopes)).Distinct().ToList(),
            time.GetUtcNow());

        if (remember)
        {
            Latest = overview;
            Changed?.Invoke();
        }
        return overview;
    }

    private static HealthEvent Merge(IEnumerable<HealthEvent> same)
    {
        var list = same.ToList();
        return list[0] with
        {
            EnvironmentName = string.Join(", ", list.Select(e => e.EnvironmentName).OfType<string>().Distinct()) is { Length: > 0 } names ? names : null,
            Subscriptions = list.SelectMany(e => e.Subscriptions).Distinct().ToList(),
        };
    }
}

/// <summary>What provider health means for you. Pure, so it's unit tested.</summary>
public static class HealthRules
{
    public static readonly TimeSpan MaintenanceWarning = TimeSpan.FromDays(3);

    /// <summary>Planned maintenance that hasn't finished, soonest first.</summary>
    public static IReadOnlyList<HealthEvent> UpcomingMaintenance(IEnumerable<HealthEvent> events, DateTimeOffset now) =>
        events.Where(e => e.Kind == HealthEventKind.PlannedMaintenance && e.Active && (e.End is null || e.End > now))
            .OrderBy(e => e.Start ?? DateTimeOffset.MaxValue)
            .ToList();

    public static bool InProgress(HealthEvent e, DateTimeOffset now) => e.Start <= now && (e.End is null || e.End > now);

    public static IReadOnlyList<FindingReport> Findings(HealthOverview health, DateTimeOffset now)
    {
        var findings = new List<FindingReport>();
        foreach (var e in health.Events.Where(e => e.Active))
        {
            var (severity, title) = e.Kind switch
            {
                HealthEventKind.ServiceIssue => (e.Severity ?? Severity.Error, $"Service issue: {e.Title}"),
                HealthEventKind.SecurityAdvisory => (Severity.Warning, $"Security advisory: {e.Title}"),
                HealthEventKind.PlannedMaintenance when e.Start is { } start && start - now <= MaintenanceWarning =>
                    (Severity.Info, InProgress(e, now) ? $"Maintenance in progress: {e.Title}" : $"Maintenance soon: {e.Title}"),
                _ => ((Severity?)null, ""),
            };
            if (severity is not { } s)
                continue;

            findings.Add(new FindingReport($"event/{e.Provider}/{e.Id}", s, title, Describe(e))
            {
                Provider = e.Provider,
                EnvironmentName = e.EnvironmentName,
                Explanation = new Explanation($"health.{e.Kind}", e.Kind switch
                    {
                        HealthEventKind.ServiceIssue => "The provider is having a problem",
                        HealthEventKind.SecurityAdvisory => "Security advisory",
                        _ => "Planned maintenance",
                    },
                    e.Kind == HealthEventKind.ServiceIssue
                        ? "This one is on the provider's side, not yours: it's reported by the provider for services and regions you use."
                        : "The provider has announced this for services and regions you use.",
                    ["Read the provider's updates on the status page.", "Check whether the affected services and regions match what's failing."]),
                Evidence = e.Link is { } link ? [new EvidenceLink("The provider's status page", link)] : [],
            });
        }

        foreach (var r in health.Resources)
        {
            var severity = r.State.Equals("Unavailable", StringComparison.OrdinalIgnoreCase) ? Severity.Error : Severity.Warning;
            findings.Add(new FindingReport($"resource/{r.Provider}/{r.ResourceId.ToLowerInvariant()}", severity,
                $"{r.Name} is {r.State.ToLowerInvariant()}", r.Summary ?? $"The provider reports {r.Name} as {r.State}.")
            {
                Provider = r.Provider,
                ResourceId = r.ResourceId,
                EnvironmentName = r.EnvironmentName,
                Explanation = new Explanation("health.resource", $"Resource {r.State.ToLowerInvariant()}",
                    r.Reason is { Length: > 0 } reason
                        ? $"The provider's health check for this resource says it's {r.State.ToLowerInvariant()} ({reason})."
                        : $"The provider's health check for this resource says it's {r.State.ToLowerInvariant()}.",
                    r.Reason is { Length: > 0 }
                        ? ["\"Platform initiated\" means the provider's side; \"User initiated\" means a change made by someone with access.",
                           "Check for an active service issue in the same region."]
                        : ["Check for an active service issue in the same region."]),
            });
        }
        return findings;
    }

    private static string Describe(HealthEvent e)
    {
        var where = string.Join("; ", new[]
        {
            e.Services.Count > 0 ? $"Services: {string.Join(", ", e.Services)}" : null,
            e.Regions.Count > 0 ? $"Regions: {string.Join(", ", e.Regions)}" : null,
            e.Start is { } s ? $"From {s:yyyy-MM-dd HH:mm} UTC" + (e.End is { } end ? $" to {end:yyyy-MM-dd HH:mm} UTC" : "") : null,
        }.OfType<string>());
        return where.Length > 0 ? where : e.Summary;
    }
}
