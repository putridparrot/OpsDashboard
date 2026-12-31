using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;
using OpsDashboard.Plugins.Kubernetes.Clusters;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

public sealed class ClusterDirectoryTests
{
    private sealed class Cloud : IOpsPlugin
    {
        public string Id => "cloud";
        public string Name => "Cloud";
        public string Description => "";
        public IReadOnlyList<NavItem> NavItems => [];
        public IReadOnlyList<PluginPart> Parts => [new("kubernetes", "Clusters", "") { Registers = [typeof(IKubernetesClusterProvider)] }];
        public void ConfigureServices(IServiceCollection services) { }
    }

    [Theory]
    [InlineData("cloud/kubernetes", 0)]
    [InlineData("cloud/other", 1)]
    public async Task Clusters_switched_off_on_purpose_are_not_a_blind_spot(string off, int blindSpots)
    {
        var plugins = new PluginCatalog([new LoadedPlugin("cloud", "Cloud", "", null, new Cloud(), true)], [off]);
        var directory = new ClusterDirectory([], new ExplanationEngine([]), TimeProvider.System, plugins);
        var environment = new EnvironmentDefinition { Name = "prod", Scopes = [new CloudScope("cloud", ScopeKinds.Subscription, "s1")] };

        var list = await directory.ListAsync([environment], TestContext.Current.CancellationToken);

        Assert.Equal(blindSpots, list.BlindSpots.Count);
    }
}
