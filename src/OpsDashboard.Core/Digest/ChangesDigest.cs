using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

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
        var counts = changes.GroupBy(c => c.Kind).OrderBy(g => Rank(g.Key)).Select(g => g.Key switch
        {
            ChangeKind.Deployment => Plural(g.Count(), "deployment or rollout", "deployments and rollouts"),
            ChangeKind.Configuration => Plural(g.Count(), "configuration change", "configuration changes"),
            ChangeKind.Change => Plural(g.Count(), "resource change", "resource changes"),
            ChangeKind.ProviderHealth => Plural(g.Count(), "provider event", "provider events"),
            _ => Plural(g.Count(), "other change", "other changes"),
        });

        // What people most want to see first: releases and settings, then outages; resource changes are often noisy.
        static int Rank(ChangeKind kind) => kind switch
        {
            ChangeKind.Deployment => 0,
            ChangeKind.Configuration => 1,
            ChangeKind.ProviderHealth => 2,
            _ => 3,
        };

        return new DigestSection("Changes", "History")
        {
            Summary = changes.Count == 0 ? "nothing recorded" : string.Join(", ", counts),
            NeedsAttention = false,
            Href = "timeline",
            Items = changes.OrderBy(c => Rank(c.Kind)).ThenByDescending(c => c.At).Take(12).Select(c =>
                new DigestItem(c.Kind == ChangeKind.ProviderHealth ? Severity.Warning : Severity.Info, c.Title)
                {
                    Detail = c.Actor,
                    EnvironmentName = c.EnvironmentName,
                    At = c.At,
                    Href = c.Href,
                }).ToList(),
        };
    }
}
