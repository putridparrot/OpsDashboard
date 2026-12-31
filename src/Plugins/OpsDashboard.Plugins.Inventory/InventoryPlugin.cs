using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Plugins.Inventory;

/// <summary>The cloud-neutral Resources page. It uses whichever inventory providers the other plugins register.</summary>
public sealed class InventoryPlugin : IOpsPlugin
{
    public string Id => "inventory";

    public string Name => "Resource inventory";

    public string Description => "Search every resource across your selected environments and clouds.";

    public string Group => PluginGroups.Platform;

    public IReadOnlyList<NavItem> NavItems { get; } = [new("Resources", "resources", "Server", 50)];

    public void ConfigureServices(IServiceCollection services)
    {
    }
}
