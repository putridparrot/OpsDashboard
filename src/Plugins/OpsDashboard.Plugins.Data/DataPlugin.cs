using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Data;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Signals;

namespace OpsDashboard.Plugins.Data;

/// <summary>Search services and file storage: indexes, indexers and saved searches; browsing files and watching folders. Cloud-neutral.</summary>
public sealed class DataPlugin : IOpsPlugin
{
    public const string PluginId = "data";

    public string Id => PluginId;

    public string Name => "Search and files";

    public string Description =>
        "Search indexes, indexer failures and saved searches with alerts; browse, preview and download files in storage, and get told when a folder " +
        "stops receiving new ones. Read-only.";

    public string Group => PluginGroups.Platform;

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new("Search", "search", "DatabaseSearch", 53),
        new("Files", "blobs", "FolderOpen", 54),
    ];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<SearchService>();
        services.AddSingleton<BlobService>();
        services.AddSingleton<IMonitorTask, IndexerCheck>();
        services.AddSingleton<IMonitorTask, SavedSearchCheck>();
        services.AddSingleton<IMonitorTask, FolderWatchCheck>();
        services.AddSingleton<ISignalSource, DataSignals>();
        services.AddSingleton<IDigestContributor, DataDigest>();
        services.AddSingleton<IResourceLinkProvider, DataResourceLinks>();
    }
}

/// <summary>Kept with the app's settings, so it's exported and imported with them. Whether keys may be used isn't here: see <see cref="SearchKeyPolicy"/>.</summary>
public sealed class DataSettings
{
    public List<SavedSearchQuery> Searches { get; set; } = [];

    public List<BlobWatch> Watches { get; set; } = [];
}

/// <summary>From a search service or storage account on the Resources page to these pages.</summary>
public sealed class DataResourceLinks : IResourceLinkProvider
{
    public IEnumerable<ResourceLink> LinksFor(CloudResource resource)
    {
        var environment = resource.EnvironmentName is { } name ? $"env={Uri.EscapeDataString(name)}&" : "";
        if (resource.Type.Equals("microsoft.search/searchservices", StringComparison.OrdinalIgnoreCase))
            yield return new ResourceLink("Indexes and indexers", $"search?{environment}q={Uri.EscapeDataString(resource.Name)}");
        else if (resource.Type.Equals("microsoft.storage/storageaccounts", StringComparison.OrdinalIgnoreCase))
            yield return new ResourceLink("Browse its files", $"blobs?{environment}account={Uri.EscapeDataString(resource.Name)}");
    }
}
