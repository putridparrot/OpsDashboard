using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Changes;

/// <summary>
/// Provider outages and maintenance that started or ended in the range, and resources that became unavailable, from
/// every provider's service health. So a timeline or "What changed?" shows when the cloud itself was the cause.
/// </summary>
public sealed class ServiceHealthChanges(IEnumerable<IServiceHealthProvider> providers, TimeProvider time) : IChangeSource
{
    private readonly IReadOnlyList<IServiceHealthProvider> _providers = providers.ToList();

    public string Name => "Service health";

    public async Task<ProviderResult<IReadOnlyList<ChangeEvent>>> GetChangesAsync(ChangeQuery query, CancellationToken cancellationToken)
    {
        var history = time.GetUtcNow() - query.From + TimeSpan.FromDays(1);
        var work = from env in query.Environments
                   from provider in _providers
                   let scopes = env.ScopesFor(provider.Provider)
                   where scopes.Count > 0
                   select ReadAsync(env, provider, scopes, history, query, cancellationToken);
        var results = await Task.WhenAll(work);
        return new ProviderResult<IReadOnlyList<ChangeEvent>>(
            results.SelectMany(r => r.Value).ToList(),
            results.SelectMany(r => r.BlindSpots).ToList());
    }

    private static async Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ReadAsync(EnvironmentDefinition env, IServiceHealthProvider provider,
        IReadOnlyList<CloudScope> scopes, TimeSpan history, ChangeQuery query, CancellationToken cancellationToken)
    {
        var events = await provider.ListEventsAsync(scopes, history, cancellationToken);
        var resources = await provider.ListUnhealthyResourcesAsync(scopes, cancellationToken);
        return new ProviderResult<IReadOnlyList<ChangeEvent>>(
            ToChanges(events.Value, resources.Value, query.From, query.To, env.Name, provider.Provider),
            [.. events.BlindSpots, .. resources.BlindSpots]);
    }

    /// <summary>Outages and maintenance starting or ending in the range, and resources unavailable since a time in it.</summary>
    public static IReadOnlyList<ChangeEvent> ToChanges(IEnumerable<HealthEvent> events, IEnumerable<ResourceHealthStatus> resources,
        DateTimeOffset from, DateTimeOffset to, string environment, string provider)
    {
        bool Inside(DateTimeOffset? t) => t is { } at && at >= from && at <= to;
        var changes = new List<ChangeEvent>();
        foreach (var e in events.Where(e => e.Kind is HealthEventKind.ServiceIssue or HealthEventKind.PlannedMaintenance))
        {
            var what = e.Kind == HealthEventKind.ServiceIssue ? "outage" : "maintenance";
            var detail = string.Join(" · ", new[] { string.Join(", ", e.Services), string.Join(", ", e.Regions), e.TrackingId }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (Inside(e.Start))
                changes.Add(new ChangeEvent(e.Start!.Value, $"{provider} {what} began: {e.Title}", ChangeKind.ProviderEvent, e.Source)
                {
                    Detail = detail, Provider = provider, EnvironmentName = environment
                });
            if (!e.Active && Inside(e.End))
                changes.Add(new ChangeEvent(e.End!.Value, $"{provider} {what} ended: {e.Title}", ChangeKind.ProviderEvent, e.Source)
                {
                    Detail = detail, Provider = provider, EnvironmentName = environment
                });
        }

        changes.AddRange(resources.Where(r => Inside(r.Since)).Select(r =>
            new ChangeEvent(r.Since!.Value, $"{r.Name} became {r.State.ToLowerInvariant()}", ChangeKind.ProviderEvent, r.Source)
            {
                Detail = string.Join(" · ", new[] { r.ResourceType, r.Summary, r.Reason }.Where(s => !string.IsNullOrWhiteSpace(s))),
                Provider = provider,
                EnvironmentName = environment,
                ResourceId = r.ResourceId,
            }));
        return changes;
    }
}
