using OpsDashboard.Core.Data;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Plugins.Data;

/// <summary>Storage accounts in the environments, their files, and the watched folders.</summary>
public sealed class BlobService(IEnumerable<IBlobProvider> providers, SettingsService settings, ExplanationEngine explanations)
{
    public const int PreviewBytes = 64 * 1024;
    private readonly IReadOnlyList<IBlobProvider> _providers = providers.ToList();

    public bool Covers(EnvironmentDefinition environment) => _providers.Any(p => environment.ScopesFor(p.Provider).Count > 0);

    public IReadOnlyList<BlobWatch> Watches => settings.Plugin<DataSettings>(DataPlugin.PluginId).Watches;

    public void Save(BlobWatch watch) => settings.UpdatePlugin<DataSettings>(DataPlugin.PluginId, s =>
    {
        s.Watches.RemoveAll(w => w.Id == watch.Id);
        s.Watches.Add(watch);
    });

    public void Delete(Guid id) => settings.UpdatePlugin<DataSettings>(DataPlugin.PluginId, s => s.Watches.RemoveAll(w => w.Id == id));

    public Task<Gathered<StorageAccountInfo>> ListAccountsAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken) =>
        ProviderFanOut.ListAsync(environments.Where(Covers).ToList(), _providers, p => p.Provider, p => p.SourceName, "storage accounts",
            (p, scopes, ct) => p.ListAccountsAsync(scopes, ct), (a, env) => a with { EnvironmentName = env.Name }, explanations, cancellationToken);

    public Task<IReadOnlyList<string>> ListContainersAsync(StorageAccountInfo account, CancellationToken cancellationToken) => For(account).ListContainersAsync(account, cancellationToken);

    public Task<BlobListing> ListAsync(StorageAccountInfo account, string container, string prefix, CancellationToken cancellationToken) => For(account).ListAsync(account, container, prefix, cancellationToken);

    public async Task<string> PreviewAsync(StorageAccountInfo account, string container, BlobItem blob, CancellationToken cancellationToken) =>
        BlobRules.Preview(await For(account).ReadStartAsync(account, container, blob.Name, PreviewBytes, cancellationToken), blob.Name);

    /// <returns>Where it was saved.</returns>
    public Task<string> DownloadAsync(StorageAccountInfo account, string container, BlobItem blob, CancellationToken cancellationToken) =>
        DownloadsFolder.SaveAsync(DownloadsFolder.Default, blob.FileName, file => For(account).DownloadAsync(account, container, blob.Name, file, cancellationToken));

    /// <summary>Looks for the newest file in each watched folder of these environments.</summary>
    public async Task<IReadOnlyList<BlobWatchResult>> CheckAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var results = new List<BlobWatchResult>();
        foreach (var group in Watches.GroupBy(w => w.Environment, StringComparer.OrdinalIgnoreCase))
        {
            if (environments.FirstOrDefault(e => e.Name.Equals(group.Key, StringComparison.OrdinalIgnoreCase)) is not { } environment)
                continue;
            var accounts = await ListAccountsAsync([environment], cancellationToken);
            foreach (var watch in group)
                results.Add(await CheckAsync(watch, accounts, cancellationToken));
        }
        return results;
    }

    private async Task<BlobWatchResult> CheckAsync(BlobWatch watch, Gathered<StorageAccountInfo> accounts, CancellationToken cancellationToken)
    {
        if (accounts.Items.FirstOrDefault(a => a.Name.Equals(watch.Account, StringComparison.OrdinalIgnoreCase)) is not { } account)
        {
            return new BlobWatchResult(watch, null, accounts.BlindSpots.FirstOrDefault(b => b.Explanation is not null)?.Explanation
                ?? new Explanation("data.account-missing", $"Storage account {watch.Account} isn't in {watch.Environment}",
                    "It was deleted, renamed or moved, or the environment's scopes changed.", ["Check the environment's scopes in Settings → Environments.", "Delete the watch if the account is gone."]));
        }
        try
        {
            return new BlobWatchResult(watch, await For(account).NewestAsync(account, watch.Container, watch.Prefix, cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new BlobWatchResult(watch, null, explanations.Explain(ex, $"Looking for new files in {watch.Path}", account.Provider));
        }
    }

    private IBlobProvider For(StorageAccountInfo account) => _providers.First(p => p.Provider.Equals(account.Provider, StringComparison.OrdinalIgnoreCase));
}
