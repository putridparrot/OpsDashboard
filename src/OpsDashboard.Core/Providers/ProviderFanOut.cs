using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Providers;

/// <summary>What every provider returned for every environment, with what couldn't be read.</summary>
public sealed record Gathered<T>(IReadOnlyList<T> Items, IReadOnlyList<BlindSpot> BlindSpots, IReadOnlyList<string> Commands)
{
    public bool Truncated { get; init; }

    public static Gathered<T> Empty { get; } = new([], [], []);
}

/// <summary>
/// Asks each provider about each environment's scopes for that provider, at once. A provider that fails becomes a blind
/// spot for that environment rather than failing the rest; an environment no provider covers is a blind spot too.
/// </summary>
public static class ProviderFanOut
{
    /// <param name="capability">What the providers read, for blind spots, e.g. "message queues".</param>
    /// <param name="stamp">Tags an item with the environment it came from.</param>
    public static async Task<Gathered<T>> ListAsync<TProvider, T>(
        IReadOnlyList<EnvironmentDefinition> environments,
        IReadOnlyList<TProvider> providers,
        Func<TProvider, string> providerName,
        Func<TProvider, string> sourceName,
        string capability,
        Func<TProvider, IReadOnlyList<CloudScope>, CancellationToken, Task<ProviderResult<IReadOnlyList<T>>>> call,
        Func<T, EnvironmentDefinition, T> stamp,
        ExplanationEngine explanations,
        CancellationToken cancellationToken)
    {
        var blindSpots = new List<BlindSpot>();
        var work = new List<Task<(EnvironmentDefinition Env, TProvider Provider, ProviderResult<IReadOnlyList<T>>? Result, Exception? Error)>>();
        foreach (var env in environments)
        {
            var covering = providers.Select(p => (Provider: p, Scopes: env.ScopesFor(providerName(p)))).Where(x => x.Scopes.Count > 0).ToList();
            if (covering.Count == 0)
            {
                blindSpots.Add(new BlindSpot(capability, env.Name, providers.Count == 0
                    ? $"No enabled plugin reads {capability}. A plugin, or part of one, may be switched off on the Plugins page."
                    : $"None of {env.Name}'s scopes belong to a provider that reads {capability}."));
                continue;
            }

            work.AddRange(covering.Select(async x =>
            {
                try
                {
                    return (env, x.Provider, (ProviderResult<IReadOnlyList<T>>?)await call(x.Provider, x.Scopes, cancellationToken), (Exception?)null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    return (env, x.Provider, null, ex);
                }
            }));
        }

        var items = new List<T>();
        var commands = new List<string>();
        var truncated = false;
        foreach (var (env, provider, result, error) in await Task.WhenAll(work))
        {
            if (result is not null)
            {
                items.AddRange(result.Value.Select(i => stamp(i, env)));
                blindSpots.AddRange(result.BlindSpots);
                commands.AddRange(result.Commands);
                truncated |= result.Truncated;
            }
            else if (error is not null)
            {
                var why = explanations.Explain(error, $"Reading {capability} in {env.Name}", providerName(provider));
                blindSpots.Add(new BlindSpot(sourceName(provider), $"{capability} in {env.Name}", why.Summary, why));
            }
        }
        return new Gathered<T>(items, blindSpots, commands.Distinct().ToList()) { Truncated = truncated };
    }
}
