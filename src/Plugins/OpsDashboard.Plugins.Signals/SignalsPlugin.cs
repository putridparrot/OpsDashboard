using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Signals;

namespace OpsDashboard.Plugins.Signals;

/// <summary>The Signals page and the check that collects them. What's measured comes from every plugin's <see cref="ISignalSource"/>.</summary>
public sealed class SignalsPlugin : IOpsPlugin
{
    public string Id => SignalSettings.PluginId;

    public string Name => "Signals";

    public string Description =>
        "Numbers tracked over time (dead letters, database storage, quotas, node pools, response times…) with rules like \"went up\", " +
        "\"over 80% of its limit\" and \"will be full within 7 days\". History is kept on this machine. Read-only.";

    public string Group => PluginGroups.Numbers;

    public IReadOnlyList<NavItem> NavItems { get; } = [new("Signals", "signals", "DataTrending", 53)];

    public void ConfigureServices(IServiceCollection services) => services.AddSingleton<IMonitorTask, SignalCheck>();
}
