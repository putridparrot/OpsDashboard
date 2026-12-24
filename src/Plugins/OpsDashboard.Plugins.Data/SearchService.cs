using OpsDashboard.Core.Data;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Plugins.Data;

/// <param name="Storage">Null when it couldn't be read.</param>
public sealed record SearchServiceView(SearchServiceInfo Service, IReadOnlyList<IndexStats> Indexes, IReadOnlyList<IndexerStatus> Indexers, SearchStorage? Storage);

public sealed record SavedSearchResult(SavedSearchQuery Query, bool Fired, string Reason, Explanation? Problem = null);

/// <summary>Search services in the environments, from every cloud plugin that has them, and the saved searches.</summary>
public sealed class SearchService(IEnumerable<ISearchProvider> providers, SettingsService settings, ExplanationEngine explanations, TimeProvider time)
{
    private readonly IReadOnlyList<ISearchProvider> _providers = providers.ToList();

    public bool Covers(EnvironmentDefinition environment) => _providers.Any(p => environment.ScopesFor(p.Provider).Count > 0);

    public IReadOnlyList<SavedSearchQuery> Saved => settings.Plugin<DataSettings>(DataPlugin.PluginId).Searches;

    public void Save(SavedSearchQuery query) => settings.UpdatePlugin<DataSettings>(DataPlugin.PluginId, s =>
    {
        var index = s.Searches.FindIndex(q => q.Id == query.Id);
        if (index >= 0)
            s.Searches[index] = query.Copy();
        else
            s.Searches.Add(query.Copy());
    });

    public void Delete(Guid id) => settings.UpdatePlugin<DataSettings>(DataPlugin.PluginId, s => s.Searches.RemoveAll(q => q.Id == id));

    public Task<Gathered<SearchServiceInfo>> ListAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken) =>
        ProviderFanOut.ListAsync(environments.Where(Covers).ToList(), _providers, p => p.Provider, p => p.SourceName, "search services",
            (p, scopes, ct) => p.ListServicesAsync(scopes, ct), (s, env) => s with { EnvironmentName = env.Name }, explanations, cancellationToken);

    /// <summary>Every service with its indexes, indexers and storage. A part that can't be read is a blind spot; the rest still shows.</summary>
    public async Task<Gathered<SearchServiceView>> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, bool indexersOnly, CancellationToken cancellationToken)
    {
        var services = await ListAsync(environments, cancellationToken);
        var results = await Task.WhenAll(services.Items.Select(async s =>
        {
            var provider = ProviderOf(s);
            var spots = new List<BlindSpot>();
            var indexers = TryAsync(s, "indexers", spots, () => provider.GetIndexersAsync(s, cancellationToken), cancellationToken);
            var indexes = indexersOnly ? Task.FromResult<IReadOnlyList<IndexStats>?>(null) : TryAsync(s, "indexes", spots, () => provider.GetIndexesAsync(s, cancellationToken), cancellationToken);
            var storage = indexersOnly ? Task.FromResult<SearchStorage?>(null) : TryAsync(s, "storage", spots, () => provider.GetStorageAsync(s, cancellationToken), cancellationToken);
            await Task.WhenAll(indexers, indexes, storage);
            return (View: new SearchServiceView(s, await indexes ?? [], await indexers ?? [], await storage), Spots: spots);
        }));
        // Refused for one reason, a service refuses everything: say so once.
        var spots = results.SelectMany(r => r.Spots.GroupBy(b => b.Reason).Select(g => g.Count() == 1 ? g.First() : g.First() with
        {
            What = $"{string.Join(", ", g.Select(b => b.What.Split(' ')[0]))} {g.First().What[(g.First().What.IndexOf(' ') + 1)..]}",
        }));
        return new Gathered<SearchServiceView>(results.Select(r => r.View).ToList(), [.. services.BlindSpots, .. spots], services.Commands);
    }

    public async Task<SearchResult> RunAsync(SavedSearchQuery query, CancellationToken cancellationToken) => await SearchAsync(query, SearchRules.Body(query), cancellationToken);

    /// <summary>Runs the saved searches that have an alert.</summary>
    public async Task<IReadOnlyList<SavedSearchResult>> CheckAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var results = new List<SavedSearchResult>();
        foreach (var query in Saved.Where(q => q.Alert is not null && environments.Any(e => e.Name.Equals(q.Environment, StringComparison.OrdinalIgnoreCase))))
        {
            try
            {
                var result = await SearchAsync(query, SearchRules.AlertBody(query), cancellationToken);
                var (fired, reason) = SearchRules.Evaluate(query.Alert!, result, time.GetUtcNow());
                results.Add(new SavedSearchResult(query, fired, reason));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var why = explanations.Explain(ex, $"Running the search '{query.Name}'");
                results.Add(new SavedSearchResult(query, false, why.Summary, why));
            }
        }
        return results;
    }

    /// <summary>The service is looked up by name in the environment, so a saved (or imported) search can only reach your own services.</summary>
    private async Task<SearchResult> SearchAsync(SavedSearchQuery query, System.Text.Json.Nodes.JsonObject body, CancellationToken cancellationToken)
    {
        var environment = settings.Current.Environments.FirstOrDefault(e => e.Name.Equals(query.Environment, StringComparison.OrdinalIgnoreCase))
            ?? throw Missing($"There's no environment called '{query.Environment}'", "It was renamed or removed since this search was saved, or the search was imported from someone else's settings.");
        var services = await ListAsync([environment], cancellationToken);
        var service = services.Items.FirstOrDefault(s => s.Name.Equals(query.Service, StringComparison.OrdinalIgnoreCase))
            ?? throw (services.BlindSpots.FirstOrDefault(b => b.Explanation is not null)?.Explanation is { } why ? new ExplainedException(why)
                : Missing($"Search service '{query.Service}' isn't in {environment.Name}", "It was deleted or renamed, or it's outside the environment's scopes."));
        return await ProviderOf(service).SearchAsync(service, query.Index, body, cancellationToken);
    }

    private static ExplainedException Missing(string summary, string cause) =>
        new(new Explanation("data.search-missing", summary, cause, ["Pick the environment and service again and save the search.", "Check the environment's scopes in Settings → Environments."]));

    private ISearchProvider ProviderOf(SearchServiceInfo service) => _providers.First(p => p.Provider.Equals(service.Provider, StringComparison.OrdinalIgnoreCase));

    private async Task<T?> TryAsync<T>(SearchServiceInfo service, string what, List<BlindSpot> spots, Func<Task<T>> read, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var why = explanations.Explain(ex, $"Reading {service.Name}'s {what}", service.Provider);
            lock (spots)
                spots.Add(new BlindSpot(ProviderOf(service).SourceName, $"{what} of {service.Name} in {service.EnvironmentName}", why.Summary, why));
            return null;
        }
    }
}
