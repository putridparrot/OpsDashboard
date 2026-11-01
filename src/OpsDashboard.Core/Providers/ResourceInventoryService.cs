using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Providers;

public sealed record InventoryResult(
    IReadOnlyList<CloudResource> Resources,
    IReadOnlyList<BlindSpot> BlindSpots,
    IReadOnlyList<string> Commands,
    bool Truncated);

/// <summary>Searches every selected environment through whichever inventory providers its scopes need.</summary>
/// <param name="discoveries">
/// Providers a plugin knows but doesn't inventory (e.g. kubeconfig contexts, which aren't cloud resources) are skipped
/// quietly; only providers no plugin knows at all are reported as blind spots.
/// </param>
public sealed class ResourceInventoryService(
    IEnumerable<IResourceInventoryProvider> providers, ExplanationEngine explanations, IEnumerable<IScopeDiscovery>? discoveries = null)
{
    private readonly IReadOnlyList<IResourceInventoryProvider> _providers = providers.ToList();
    private readonly HashSet<string> _known = (discoveries ?? []).Select(d => d.Provider).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <exception cref="ExplainedException">Every source failed, so there's nothing to show.</exception>
    public async Task<InventoryResult> SearchAsync(
        IReadOnlyList<EnvironmentDefinition> environments, ResourceQuery query, CancellationToken cancellationToken)
    {
        var blindSpots = new List<BlindSpot>();
        var calls = new List<(EnvironmentDefinition Env, IResourceInventoryProvider Provider, IReadOnlyList<CloudScope> Scopes)>();

        foreach (var env in environments)
        {
            foreach (var providerName in env.Providers)
            {
                var provider = _providers.FirstOrDefault(p => string.Equals(p.Provider, providerName, StringComparison.OrdinalIgnoreCase));
                if (provider is null)
                {
                    if (_known.Contains(providerName))
                        continue;
                    blindSpots.Add(new BlindSpot("Resources", $"{providerName} scopes in {env.Name}",
                        $"No enabled plugin lists {providerName} resources."));
                    continue;
                }
                calls.Add((env, provider, env.ScopesFor(providerName)));
            }
        }

        var results = await Task.WhenAll(calls.Select(async call =>
        {
            try
            {
                var result = await call.Provider.ListResourcesAsync(call.Scopes, query, cancellationToken);
                return (call, Result: result, Error: (Explanation?)null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return (call, Result: (ProviderResult<IReadOnlyList<CloudResource>>?)null,
                    Error: explanations.Explain(ex, "Listing resources", call.Provider.Provider));
            }
        }));

        var resources = new List<CloudResource>();
        var truncated = false;
        foreach (var (call, result, error) in results)
        {
            if (error is not null)
            {
                blindSpots.Add(new BlindSpot(call.Provider.SourceName, $"{call.Env.Name} resources", error.Summary, error));
                continue;
            }
            resources.AddRange(result!.Value.Select(r => r with { EnvironmentName = call.Env.Name }));
            blindSpots.AddRange(result.BlindSpots);
            truncated |= result.Truncated;
        }

        if (calls.Count > 0 && results.All(r => r.Error is not null))
        {
            var first = results[0].Error!;
            throw new ExplainedException(first with
            {
                Summary = $"Every resource source failed: {first.Summary}",
            });
        }

        var commands = calls.Select(c => c.Provider.DescribeCommand(c.Scopes, query)).Distinct().ToList();
        return new InventoryResult(resources, blindSpots, commands, truncated);
    }
}
