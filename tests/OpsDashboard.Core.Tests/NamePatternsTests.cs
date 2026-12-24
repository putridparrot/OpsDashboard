using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Managed;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Tests;

public sealed class NamePatternsTests
{
    [Theory]
    [InlineData("payments-*", "Payments-Dev-Signalr", true)]
    [InlineData("*-dev-*", "shop-dev-signalr-01", true)]
    [InlineData("*-dev-*", "shop-test-signalr-01", false)]
    [InlineData("exact-name", "EXACT-NAME", true)]
    [InlineData("exact-name", "exact-name-2", false)]
    [InlineData("a*a", "a", false)]
    [InlineData("*", "anything", true)]
    public void Names_match_patterns_ignoring_case(string pattern, string name, bool matches) =>
        Assert.Equal(matches, NamePatterns.Matches(pattern, name));

    [Fact]
    public void No_patterns_allow_everything() =>
        Assert.True(NamePatterns.Allows([], "x") && NamePatterns.Allows(null, "x") && !NamePatterns.Allows(["*-dev-*", "shared"], "prod-cache"));

    private sealed class FakeCaches(params string[] names) : ICacheProvider
    {
        public List<string> MetricsRead { get; } = [];

        public string Provider => "azure";

        public string SourceName => "Azure Cache for Redis";

        public Task<ProviderResult<IReadOnlyList<CacheInstance>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<CacheInstance>>(names.Select(n => new CacheInstance("azure", $"/caches/{n}", n, SourceName)).ToList(), []));

        public Task<ResourceMetrics> MetricsAsync(CacheInstance instance, TimeSpan window, CancellationToken cancellationToken)
        {
            lock (MetricsRead)
                MetricsRead.Add(instance.Name);
            return Task.FromResult(ResourceMetrics.None);
        }

        public IReadOnlyList<string> Commands(CacheInstance instance) => [];
    }

    [Fact]
    public async Task Caches_an_environment_leaves_out_are_never_read()
    {
        var caches = new FakeCaches("payments-dev-redis", "orders-dev-redis", "payments-prod-redis");
        var managed = new ManagedServicesService([caches], [], new ExplanationEngine(CommonRules.All), TimeProvider.System);
        var env = new EnvironmentDefinition { Name = "dev", Scopes = [new CloudScope("azure", ScopeKinds.Subscription, "s1")], CacheNames = ["payments-dev*"] };

        var result = await managed.CachesAsync([env], TimeSpan.FromHours(1), TestContext.Current.CancellationToken);

        Assert.Equal(["payments-dev-redis"], result.Items.Select(i => i.Cache.Name));
        Assert.Equal(["payments-dev-redis"], caches.MetricsRead);
    }
}
