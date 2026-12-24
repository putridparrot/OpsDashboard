using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Plugins.Redis.Tests;

public class RedisPluginTests
{
    private static CacheInstance Cache => new("azure", "/caches/cart", "cart", "Azure Resource Graph") { Host = "cart.redis.example" };

    [Fact]
    public void An_endpoint_added_by_hand_is_a_target()
    {
        var target = RedisTarget.From(new RedisEndpoint { Id = "1", Host = "localhost", Port = 6379, Tls = false, User = "reader" });

        Assert.Equal(("1", "localhost", 6379, false, "reader", false), (target.Id, target.Name, target.Port, target.Tls, target.User, target.IdentityAuth)); // no name: the host
        Assert.Null(target.Provider);
    }

    [Fact]
    public void A_cloud_cache_prefers_its_TLS_port()
    {
        var target = RedisTarget.From(Cache with { Port = 6379, TlsPort = 6380, IdentityAuth = true })!;

        Assert.Equal((6380, true, true, "azure"), (target.Port, target.Tls, target.IdentityAuth, target.Provider));
        Assert.Equal((6379, false), (RedisTarget.From(Cache with { Port = 6379 })!.Port, RedisTarget.From(Cache with { Port = 6379 })!.Tls));
    }

    [Fact]
    public void A_cache_without_an_address_cannot_be_connected_to()
    {
        Assert.Null(RedisTarget.From(Cache));
        Assert.Null(RedisTarget.From(Cache with { Host = "", TlsPort = 6380 }));
    }

    [Fact]
    public void The_command_line_asks_for_the_password()
    {
        var target = RedisTarget.From(Cache with { TlsPort = 6380 })!;

        Assert.Equal("redis-cli -h cart.redis.example -p 6380 --tls --askpass INFO", target.Cli("INFO"));
        Assert.Equal("redis-cli -h cart.redis.example -p 6379 --user reader --askpass INFO", (target with { Port = 6379, Tls = false, User = "reader" }).Cli("INFO"));
    }

    [Theory]
    [InlineData("Microsoft.Cache/Redis", "redis?select=%2Fsubs%2Fa%20b")]
    [InlineData("microsoft.cache/redisEnterprise", "redis?select=%2Fsubs%2Fa%20b")]
    [InlineData("Microsoft.SignalRService/SignalR", "signalr?select=%2Fsubs%2Fa%20b")]
    [InlineData("microsoft.signalrservice/webpubsub", null)]
    [InlineData("microsoft.storage/storageaccounts", null)]
    public void Resources_link_to_their_page(string type, string? url)
    {
        var resource = new CloudResource("azure", "/subs/a b", "x", type, null, null, null, new Dictionary<string, string>(), "test");

        Assert.Equal(url, new RedisResourceLinks().LinksFor(resource).SingleOrDefault()?.Url);
    }

    [Fact]
    public async Task The_plugin_composes_with_the_core()
    {
        using var db = LocalDatabase.InMemory();
        var plugin = new RedisPlugin();
        var plugins = new PluginCatalog([new LoadedPlugin(plugin.Id, plugin.Name, "", typeof(RedisPlugin).Assembly, plugin, true)]);
        await using var services = new ServiceCollection().AddLogging().AddOpsDashboardCore(db, plugins).BuildServiceProvider();

        Assert.Empty(services.GetRequiredService<RedisConnections>().Sessions);
        Assert.Contains(services.GetServices<IResourceLinkProvider>(), l => l is RedisResourceLinks);
        Assert.Contains(services.GetServices<IOverviewCards>(), c => c is Cards.ManagedCards);
        Assert.Equal("redis.oom", services.GetRequiredService<ExplanationEngine>().Explain(new ProblemContext("x", "OOM command not allowed")).RuleId);
    }
}
