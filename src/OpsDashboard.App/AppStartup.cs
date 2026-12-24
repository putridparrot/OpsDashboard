using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using OpsDashboard.Core;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Ui;

namespace OpsDashboard.App;

/// <summary>Start-up shared by every host: local database, plugins, services, background checks.</summary>
public sealed class AppStartup : IAsyncDisposable
{
    private IServiceProvider? _services;

    private AppStartup(LocalDatabase database, PluginCatalog plugins)
    {
        Database = database;
        Plugins = plugins;
    }

    public LocalDatabase Database { get; }

    public PluginCatalog Plugins { get; }

    /// <summary>Opens local data and discovers the plugins next to the executable.</summary>
    public static AppStartup Open()
    {
        var database = LocalDatabase.OpenFile(LocalDatabase.DefaultPath());
        var disabled = new SettingsService(new SettingsStore(database)).Current.DisabledPlugins;
        return new AppStartup(database, PluginCatalog.Discover(AppContext.BaseDirectory, disabled));
    }

    public void ConfigureServices(IServiceCollection services, IDesktopHost host)
    {
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddSingleton(host);
        services.AddSingleton<Core.Providers.IExternalLinks, ExternalLinks>();
        services.AddScoped<HistoryService>();
        services.AddSingleton<ProblemNotifier>();
        services.AddSingleton<IOverviewCards, Cards.AppCards>();
        services.AddOpsDashboardCore(Database, Plugins);
    }

    /// <summary>Starts background checks and desktop notifications once the container is built.</summary>
    public void Start(IServiceProvider services)
    {
        _services = services;
        services.GetRequiredService<ProblemNotifier>().Start();
        services.GetRequiredService<MonitorScheduler>().Start();
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            _services.GetRequiredService<ProblemNotifier>().Dispose();
            await _services.GetRequiredService<MonitorScheduler>().DisposeAsync();
        }
        Database.Dispose();
    }
}
