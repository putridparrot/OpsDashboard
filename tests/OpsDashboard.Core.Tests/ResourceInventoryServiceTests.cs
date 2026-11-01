using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class ResourceInventoryServiceTests
{
    private static readonly ExplanationEngine Engine = new(CommonRules.All);

    private static FakeInventory Working(string provider, params string[] names) =>
        new(provider, _ => new ProviderResult<IReadOnlyList<CloudResource>>(names.Select(n => FakeInventory.Resource(provider, n)).ToList(), []));

    private static FakeInventory Failing(string provider) =>
        new(provider, _ => throw new SdkStyleException(403, "Forbidden", "no"));

    [Fact]
    public async Task Resources_are_tagged_with_their_environment()
    {
        var service = new ResourceInventoryService([Working("fake", "a", "b")], Engine);

        var result = await service.SearchAsync([Env("prod", Scope("s1"))], new ResourceQuery(), CancellationToken.None);

        Assert.All(result.Resources, r => Assert.Equal("prod", r.EnvironmentName));
        Assert.Equal(["fake list"], result.Commands);
    }

    [Fact]
    public async Task Provider_with_no_plugin_is_a_blind_spot_not_a_failure()
    {
        var service = new ResourceInventoryService([Working("fake", "a")], Engine);

        var result = await service.SearchAsync([Env("prod", Scope("s1"), Scope("acct", provider: "aws"))], new ResourceQuery(), CancellationToken.None);

        Assert.Single(result.Resources);
        Assert.Contains("aws", Assert.Single(result.BlindSpots).What);
    }

    [Fact]
    public async Task One_failing_source_degrades_to_a_blind_spot()
    {
        var service = new ResourceInventoryService([Working("fake", "a"), Failing("other")], Engine);

        var result = await service.SearchAsync([Env("prod", Scope("s1"), Scope("x", provider: "other"))], new ResourceQuery(), CancellationToken.None);

        Assert.Single(result.Resources);
        Assert.Equal("core.forbidden", Assert.Single(result.BlindSpots).Explanation!.RuleId);
    }

    [Fact]
    public async Task Every_source_failing_throws_so_the_page_keeps_its_old_data()
    {
        var service = new ResourceInventoryService([Failing("fake")], Engine);

        var ex = await Assert.ThrowsAsync<ExplainedException>(() =>
            service.SearchAsync([Env("prod", Scope("s1"))], new ResourceQuery(), CancellationToken.None));

        Assert.Equal("core.forbidden", ex.Explanation.RuleId);
    }
}

public sealed class ResourceInventoryKnownProviderTests
{
    [Fact]
    public async Task Providers_a_plugin_knows_but_does_not_inventory_are_skipped_quietly()
    {
        var discovery = new FakeDiscovery("kubeconfig", _ => []);
        var service = new ResourceInventoryService([], new OpsDashboard.Core.Explanations.ExplanationEngine([]), [discovery]);

        var result = await service.SearchAsync([Fixtures.Env("local", Fixtures.Scope("docker-desktop", provider: "kubeconfig"))],
            new OpsDashboard.Core.Providers.ResourceQuery(), TestContext.Current.CancellationToken);

        Assert.Empty(result.BlindSpots);
        Assert.Empty(result.Resources);
    }
}
