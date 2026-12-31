using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Redis;

/// <summary>
/// Redis caches and SignalR, cloud-neutral: what cloud plugins find (Azure Cache for Redis, Azure SignalR…), plus any
/// Redis you add by hand, read with a read-only connection when you sign in to it for the session.
/// </summary>
public sealed class RedisPlugin : IOpsPlugin
{
    public const string PluginId = "redis";

    public string Id => PluginId;

    public string Name => "Redis and SignalR";

    public string Description => "Redis caches and SignalR services: settings, metrics, problems and who uses them; a read-only look inside Redis (INFO, slow commands, clients, backplane hubs, key-space summary) when you connect.";

    public string Group => PluginGroups.Platform;

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new("Redis", "redis", "Database", 50),
        new("SignalR", "signalr", "PlugConnected", 51),
    ];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<RedisConnections>();
        services.AddSingleton<IResourceLinkProvider, RedisResourceLinks>();
        services.AddSingleton<OpsDashboard.Core.Plugins.IOverviewCards, Cards.ManagedCards>();
        foreach (var rule in RedisErrors.All)
            services.AddSingleton(rule);
    }
}

public sealed class RedisResourceLinks : IResourceLinkProvider
{
    public IEnumerable<ResourceLink> LinksFor(CloudResource resource)
    {
        if (resource.Type.StartsWith("microsoft.cache/redis", StringComparison.OrdinalIgnoreCase))
            yield return new ResourceLink("Open on the Redis page", $"redis?select={Uri.EscapeDataString(resource.Id)}");
        else if (resource.Type.Equals("microsoft.signalrservice/signalr", StringComparison.OrdinalIgnoreCase))
            yield return new ResourceLink("Open on the SignalR page", $"signalr?select={Uri.EscapeDataString(resource.Id)}");
    }
}
