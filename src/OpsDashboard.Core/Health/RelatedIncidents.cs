using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Health;

/// <summary>A provider event as it was last read.</summary>
/// <param name="Followed">It affects what you follow, or your own subscriptions.</param>
public sealed record KnownEvent(HealthEvent Event, bool Followed, DateTimeOffset ReadAt);

/// <summary>An open incident at the provider, for the service an error was trying to reach.</summary>
/// <param name="Services">The affected services that match, in the provider's words.</param>
/// <param name="CheckRegion">The incident is in some regions only, and the error doesn't say which region it was about.</param>
public sealed record RelatedIncident(HealthEvent Event, IReadOnlyList<string> Services, bool CheckRegion, DateTimeOffset ReadAt);

/// <summary>
/// Links an error to what its provider reports as broken right now. Strict on purpose, because a wrong match blames the provider
/// for your own bug: same provider, same service, and the same region wherever the error names one. Pure, so it's unit tested.
/// </summary>
public static partial class IncidentRules
{
    /// <summary>Providers often date an incident later than the first errors.</summary>
    public static readonly TimeSpan LateStart = TimeSpan.FromHours(1);

    /// <param name="locations">The region of a dependency's resource, when it was looked up.</param>
    /// <param name="errorAt">When the error last happened, if known: an incident that began later didn't cause it.</param>
    public static IReadOnlyList<RelatedIncident> Related(ErrorDiagnosis diagnosis, IEnumerable<KnownEvent> events,
        Func<Dependency, string?>? locations = null, DateTimeOffset? errorAt = null)
    {
        // The service answered, and said no: missing rights, a missing resource or a wrong setting isn't an outage.
        if (diagnosis.Kind is FailureKind.Auth or FailureKind.NotFound or FailureKind.Config)
            return [];

        // An SDK's exception type comes with every kind of failure, so there the error must also look like the service's fault.
        var unanswered = diagnosis.Kind is FailureKind.Timeout or FailureKind.Refused or FailureKind.Dns;
        var dependencies = diagnosis.Dependencies.Where(d => d.Provider is not null && d.StatusNames.Count > 0)
            .Select(d => (Provider: d.Provider!, d.StatusNames, Region: d.Region ?? locations?.Invoke(d)))
            .Concat(diagnosis.Services.Where(s => s.ServiceFault || unanswered).Select(s => (s.Provider, s.StatusNames, Region: (string?)null)))
            .ToList();
        if (dependencies.Count == 0)
            return [];

        var related = new List<RelatedIncident>();
        foreach (var known in events)
        {
            var e = known.Event;
            if (e is not { Active: true, Kind: HealthEventKind.ServiceIssue } || errorAt < e.Start - LateStart)
                continue;

            var everywhere = e.Regions.Count == 0 || e.Regions.Any(r => IsIn(r, "global"));
            var matches = dependencies
                .Where(d => string.Equals(d.Provider, e.Provider, StringComparison.OrdinalIgnoreCase)
                    // Without a region in the error, only an incident in a region you follow is worth pointing at.
                    && (everywhere || (d.Region is { Length: > 0 } region ? e.Regions.Any(r => IsIn(r, region)) : known.Followed)))
                .Select(d => (d.Region, Services: e.Services.Where(s => d.StatusNames.Contains(s, StringComparer.OrdinalIgnoreCase)).ToList()))
                .Where(m => m.Services.Count > 0).ToList();
            if (matches.Count > 0)
                related.Add(new RelatedIncident(e, matches.SelectMany(m => m.Services).Distinct().ToList(),
                    !everywhere && matches.All(m => string.IsNullOrEmpty(m.Region)), known.ReadAt));
        }
        return related.DistinctBy(r => (r.Event.Provider, r.Event.Id)).OrderBy(r => r.CheckRegion).ThenByDescending(r => r.Event.Start).ToList();
    }

    /// <summary>Labels are "London (europe-west2)", "us-east-1" or "UK South"; a region is an id, or Azure's "uksouth".</summary>
    private static bool IsIn(string label, string region) =>
        Words().Split(label.Replace(" ", "")).Contains(region.Replace(" ", ""), StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"[^\w-]+")]
    private static partial Regex Words();
}
