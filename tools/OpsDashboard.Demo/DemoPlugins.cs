namespace OpsDashboard.Demo;

/// <summary>The desktop, for pages that ask about it. There is no window, so it does nothing.</summary>
public sealed class DemoDesktop : IDesktopHost
{
    public bool SupportsTray => true;
    public void ThemeChanged(bool isDark) { }
    public void ShowStatus(DesktopStatus status) { }
    public void Notify(string title, string message) { }
}

/// <summary>A real plugin's pages and text, without the public status its background check would download.</summary>
public class Offline(IOpsPlugin real) : IOpsPlugin
{
    public string Id => real.Id;
    public string Name => real.Name;
    public string Description => real.Description;
    public string Group => real.Group;
    public IReadOnlyList<NavItem> NavItems => real.NavItems;
    public IReadOnlyList<PluginPart> Parts => real.Parts;
    public virtual void ConfigureServices(IServiceCollection s) { var n = s.Count; real.ConfigureServices(s); for (var i = s.Count - 1; i >= n; i--) if (s[i].ServiceType == typeof(IServiceHealthProvider) || s[i].ServiceType == typeof(IOverviewCards)) s.RemoveAt(i); }
}

/// <summary>The Azure plugin's pages and text, with a made-up shop instead of Azure.</summary>
public sealed class DemoAzure(IOpsPlugin real) : Offline(real)
{
    public override void ConfigureServices(IServiceCollection s)
    {
        s.AddSingleton<ISignInProvider, DemoSignIn>();
        s.AddSingleton<IScopeDiscovery, DemoScopes>();
        s.AddSingleton<IMessagingProvider, DemoQueues>();
        s.AddSingleton<IExpiryProvider, DemoExpiry>();
        s.AddSingleton<IPipelineProvider, DemoJobs>();
        s.AddSingleton<IServiceMapProvider, DemoServiceMap>();
        s.AddSingleton<ITelemetryProvider, DemoTelemetry>();
        s.AddSingleton<IChangeFeed, DemoChanges>();
        s.AddSingleton<ISignalSource, DemoMetrics>();
        s.AddSingleton<IKubernetesClusterProvider, DemoClusters>();
        s.AddSingleton<IClusterMonitoringProvider, DemoClusterMonitoring>();
        s.AddSingleton<IResourceInventoryProvider, DemoInventory>();
        s.AddSingleton<ICostProvider, DemoCost>();
        s.AddSingleton<IServiceHealthProvider, DemoHealth>();
    }
}
