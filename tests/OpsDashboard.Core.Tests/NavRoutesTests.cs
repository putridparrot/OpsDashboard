using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Core.Tests;

public sealed class NavRoutesTests
{
    private static readonly string[] Menu = ["findings", "services", "kubernetes", "kubernetes/logs", "queries", "settings"];

    [Theory]
    [InlineData("kubernetes/logs", "kubernetes/logs")]
    [InlineData("kubernetes", "kubernetes")]
    [InlineData("kubernetes?tab=workloads&q=orders", "kubernetes")]
    [InlineData("kubernetes/workload?cluster=x&kind=Deployment", "kubernetes")]
    [InlineData("queries?id=1234", "queries")]
    [InlineData("services#map", "services")]
    [InlineData("", null)]
    [InlineData("kubernetes-extra", null)]
    public void The_most_specific_menu_item_owns_the_page(string path, string? expected) =>
        Assert.Equal(expected, NavRoutes.MostSpecific(path, Menu));
}
