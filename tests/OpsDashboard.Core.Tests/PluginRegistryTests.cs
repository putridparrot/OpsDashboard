using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Tests;

public sealed class PluginRegistryTests
{
    [Fact]
    public void Contributions_are_named_and_counted_in_a_fixed_order()
    {
        var services = new[] { typeof(IExplanationRule), typeof(IMonitorTask), typeof(ISignInProvider), typeof(IExplanationRule), typeof(string) };

        var contributions = PluginCapabilities.Describe(services);

        Assert.Equal(["Sign-in", "Background checks", "\"Why?\" rules"], contributions.Select(c => c.Label));
        Assert.Equal(2, contributions.Single(c => c.Label == "\"Why?\" rules").Count);
    }

    [Fact]
    public void Unknown_plugins_contribute_nothing() =>
        Assert.Empty(new PluginRegistry(new Dictionary<string, IReadOnlyList<Type>>()).ServicesOf("missing"));
}
