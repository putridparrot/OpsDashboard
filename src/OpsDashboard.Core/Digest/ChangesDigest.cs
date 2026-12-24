using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Digest;

/// <summary>The digest's Changes section: deployments, rollouts, configuration and infrastructure changes, and provider events.</summary>
public sealed class ChangesDigest(ChangeService changes, TimeProvider time) : IDigestContributor
{
    public int Order => 20;

    public async Task<DigestSection?> GetSectionAsync(DigestScope scope, CancellationToken cancellationToken)
    {
        if (!changes.HasSources)
            return null;
        var list = await changes.GetAsync(new ChangeQuery(scope.Environments, scope.Since, time.GetUtcNow()), cancellationToken);
        return Section(list.Changes);
    }

    public static DigestSection Section(IReadOnlyList<ChangeEvent> changes)
    {
        static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
        var counts = changes.GroupBy(c => c.Kind).OrderBy(g => g.Key).Select(g => g.Key switch
        {
            ChangeKind.Deployment => Plural(g.Count(), "deployment", "deployments"),
            ChangeKind.Rollout => Plural(g.Count(), "rollout", "rollouts"),
            ChangeKind.Configuration => Plural(g.Count(), "configuration change", "configuration changes"),
            ChangeKind.Infrastructure => Plural(g.Count(), "resource change", "resource changes"),
            ChangeKind.ProviderEvent => Plural(g.Count(), "provider event", "provider events"),
            _ => Plural(g.Count(), "other change", "other changes"),
        });

        // What people most want to see first: releases and settings, then outages; resource changes are often noisy.
        static int Rank(ChangeKind kind) => kind switch
        {
            ChangeKind.Deployment or ChangeKind.Rollout => 0,
            ChangeKind.Configuration => 1,
            ChangeKind.ProviderEvent => 2,
            _ => 3,
        };

        return new DigestSection("Changes", "History")
        {
            Summary = changes.Count == 0 ? "nothing recorded" : string.Join(", ", counts),
            NeedsAttention = false,
            Href = "timeline",
            Items = changes.OrderBy(c => Rank(c.Kind)).ThenByDescending(c => c.At).Take(12).Select(c =>
                new DigestItem(c.Kind == ChangeKind.ProviderEvent ? Severity.Warning : Severity.Info, c.Title)
                {
                    Detail = c.Actor,
                    EnvironmentName = c.EnvironmentName,
                    At = c.At,
                    Href = c.Href,
                }).ToList(),
        };
    }
}
