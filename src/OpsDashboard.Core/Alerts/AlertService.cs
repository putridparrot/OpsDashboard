using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Alerts;

public sealed record AlertOverview(IReadOnlyList<CloudAlert> Alerts, IReadOnlyList<BlindSpot> BlindSpots, IReadOnlyList<string> Commands, DateTimeOffset At)
{
    public IReadOnlyList<AlertGroup> Groups { get; } = AlertRules.Group(Alerts);
}

/// <summary>Cloud monitoring alerts across environments, each environment read with its own scopes.</summary>
public sealed class AlertService(IEnumerable<IAlertProvider> providers, ExplanationEngine explanations, TimeProvider time)
{
    private readonly IReadOnlyList<IAlertProvider> _providers = providers.ToList();

    /// <summary>The background check's latest result, for the Overview.</summary>
    public AlertOverview? Latest { get; set; }

    public bool HasProviders => _providers.Count > 0;

    /// <param name="provider">Only this provider (e.g. "azure" for the Azure alerts page), or all.</param>
    /// <exception cref="ExplainedException">Every source failed.</exception>
    public async Task<AlertOverview> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, TimeSpan history, CancellationToken cancellationToken, string? provider = null)
    {
        history = AlertRules.Clamp(history);
        var calls = environments
            .SelectMany(env => _providers
                .Where(p => provider is null || string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase))
                .Select(p => (Env: env, Provider: p, Scopes: env.ScopesFor(p.Provider))))
            .Where(c => c.Scopes.Count > 0)
            .ToList();

        var results = await Task.WhenAll(calls.Select(async c =>
        {
            try
            {
                return (Call: c, Result: await c.Provider.ListAlertsAsync(c.Scopes, history, cancellationToken), Error: (Explanation?)null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                return (Call: c, Result: (ProviderResult<IReadOnlyList<CloudAlert>>?)null, Error: explanations.Explain(ex, "Reading alerts", c.Provider.Provider));
            }
        }));

        if (calls.Count > 0 && results.All(r => r.Error is not null))
            throw new ExplainedException(results[0].Error!);

        var alerts = new List<CloudAlert>();
        var blindSpots = new List<BlindSpot>();
        foreach (var r in results)
        {
            if (r.Error is { } error)
            {
                blindSpots.Add(new BlindSpot(r.Call.Provider.SourceName, $"{r.Call.Env.Name} alerts", error.Summary, error));
                continue;
            }
            alerts.AddRange(r.Result!.Value.Select(a => a with { EnvironmentName = r.Call.Env.Name }));
            blindSpots.AddRange(r.Result.BlindSpots);
        }

        // Environments sharing a subscription see the same alert: list it once, naming them all.
        var merged = alerts
            .GroupBy(a => (a.Provider, Id: a.Id.ToLowerInvariant()))
            .Select(g => g.First() with { EnvironmentName = string.Join(", ", g.Select(a => a.EnvironmentName).Distinct()) })
            .OrderByDescending(a => a.Start)
            .ToList();
        return new AlertOverview(merged, blindSpots, calls.SelectMany(c => c.Provider.DescribeCommands(c.Scopes, history)).Distinct().ToList(), time.GetUtcNow());
    }
}
