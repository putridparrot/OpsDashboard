using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Monitoring;

/// <summary>Checks every scope in your environments is still visible to your sign-in.</summary>
public sealed class ScopeAccessCheck(IEnumerable<IScopeDiscovery> discoveries, ExplanationEngine explanations) : IMonitorTask
{
    private readonly IReadOnlyList<IScopeDiscovery> _discoveries = discoveries.ToList();

    public string Id => "core.scope-access";

    public string Name => "Environment scopes";

    public string Description => "Checks each subscription, resource group, account or project in your environments still exists and is visible to you.";

    public TimeSpan Interval => TimeSpan.FromMinutes(30);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var findings = new List<FindingReport>();
        var blindSpots = new List<BlindSpot>();
        var listed = new Dictionary<string, IReadOnlyList<CloudScope>?>(StringComparer.OrdinalIgnoreCase);

        foreach (var env in context.Environments)
        {
            foreach (var scope in env.Scopes)
            {
                var discovery = _discoveries.FirstOrDefault(d => string.Equals(d.Provider, scope.Provider, StringComparison.OrdinalIgnoreCase));
                if (discovery is null)
                    continue; // The sign-in check already reports providers with no plugin.

                var parent = discovery.GetParent(scope);
                var siblings = await ListAsync(discovery, parent, listed, blindSpots, cancellationToken);
                if (siblings is null || siblings.Any(s => s.SameAs(scope)))
                    continue;

                findings.Add(new FindingReport($"{env.Id}/{scope.Provider}/{scope.Id}", Severity.Warning,
                    $"Can't see {scope.Label} in {env.Name}",
                    $"The {scope.Kind} is in your {env.Name} environment, but your {scope.Provider} sign-in can't see it, so nothing in it is being checked.")
                {
                    Provider = scope.Provider,
                    ResourceId = scope.Id,
                    EnvironmentName = env.Name,
                    Explanation = NotVisible(scope, discovery.ShowScopeCommand(scope)),
                });
            }
        }

        return new MonitorResult(findings, blindSpots);
    }

    internal static Explanation NotVisible(CloudScope scope, string command) => new(
        "core.scope-not-visible",
        "Scope not visible to your sign-in",
        $"The {scope.Kind} wasn't in the list your identity can see. It may have been deleted or renamed, be in a different tenant or account from the one you're signed in to, or you may have lost your read role on it.",
        [
            "Run the command below; an error there confirms it's an access or existence problem.",
            "Check you're signed in to the right tenant or account.",
            "If it was deleted or moved, update the environment in Settings.",
        ],
        command);

    private async Task<IReadOnlyList<CloudScope>?> ListAsync(
        IScopeDiscovery discovery, CloudScope? parent, Dictionary<string, IReadOnlyList<CloudScope>?> cache,
        List<BlindSpot> blindSpots, CancellationToken cancellationToken)
    {
        var key = $"{discovery.Provider}|{parent?.Kind}|{parent?.Id}";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        IReadOnlyList<CloudScope>? scopes;
        try
        {
            scopes = await discovery.ListScopesAsync(parent, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var why = explanations.Explain(ex, "Listing scopes", discovery.Provider, parent?.Id);
            blindSpots.Add(new BlindSpot(Name, parent is null ? $"{discovery.Provider} scopes" : $"scopes in {parent.Label}", why.Summary, why));
            scopes = null;
        }
        cache[key] = scopes;
        return scopes;
    }
}
