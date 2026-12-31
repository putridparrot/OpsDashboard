using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Pages;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Queries;
using OpsDashboard.Core.Services;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core;

public static class CoreServices
{
    /// <summary>Registers the core, then lets each enabled plugin add its services.</summary>
    public static IServiceCollection AddOpsDashboardCore(this IServiceCollection services, LocalDatabase database, PluginCatalog plugins)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(database);
        services.AddSingleton(plugins);
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<FindingStore>();
        services.AddSingleton<CheckRunStore>();
        services.AddSingleton<DocumentStore>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<FindingService>();
        services.AddSingleton<PageCache>();
        services.AddSingleton<ExplanationEngine>();
        services.AddSingleton<ResourceInventoryService>();
        services.AddSingleton<MonitorScheduler>();
        services.AddSingleton<ServiceHealthService>();
        services.AddSingleton<Alerts.AlertService>();
        services.AddSingleton<Timeline.TimelineService>();
        services.AddSingleton<BlindSpots.BlindSpotService>();
        services.AddSingleton<QueryService>();
        services.AddSingleton<ServiceMapService>();
        services.AddSingleton<Managed.ManagedServicesService>();
        services.AddSingleton<ErrorInsightService>();
        services.AddSingleton<Changes.ChangeService>();
        services.AddSingleton<Catalog.ServiceCatalogService>();
        services.AddSingleton<Telemetry.TelemetryService>();
        services.AddSingleton<Planning.PlannedWorkService>();
        services.AddSingleton<Digest.DigestService>();
        services.AddSingleton<Digest.TeamsWebhook>();
        services.AddSingleton<BlindSpotHistory>();
        services.AddSingleton<HttpHealthCheckService>();
        services.AddSingleton<Signals.SignalStore>();
        services.AddSingleton<Signals.SignalService>();
        services.AddSingleton<Releases.ReleaseService>();
        services.AddSingleton<Snapshots.SnapshotStore>();
        services.AddSingleton<Data.SearchKeyPolicy>();
        // Telemetry looks up changes, and releases (which are changes) are spotted from telemetry, so the change sources ask later.
        services.AddSingleton(sp => new Lazy<Releases.ReleaseService>(sp.GetRequiredService<Releases.ReleaseService>));

        var registrations = new Dictionary<string, IReadOnlyList<Type>>(StringComparer.OrdinalIgnoreCase);
        var before = services.Count;
        foreach (var rule in CommonRules.All)
            services.AddSingleton<IExplanationRule>(rule);
        services.AddSingleton<IExplanationRule, ErrorInsightRule>();
        services.AddSingleton<IErrorKnowledge, Telemetry.TelemetryErrorKnowledge>();
        services.AddSingleton<IMonitorTask, SignInCheck>();
        services.AddSingleton<IMonitorTask, ScopeAccessCheck>();
        services.AddSingleton<IMonitorTask, ProviderHealthCheck>();
        services.AddSingleton<IMonitorTask, Alerts.AlertsCheck>();
        services.AddSingleton<IChangeFeed, Timeline.AlertChangeFeed>();
        services.AddSingleton<IChangeFeed, Timeline.ProviderHealthChangeFeed>();
        services.AddSingleton<IChangeFeed, Timeline.PlannedWorkFeed>();
        services.AddSingleton<IMonitorTask, PinnedQueriesCheck>();
        services.AddSingleton<IMonitorTask, ServicesCheck>();
        services.AddSingleton<IMonitorTask, Managed.ManagedServicesCheck>();
        services.AddSingleton<IMonitorTask, LongBlindSpotCheck>();
        services.AddSingleton<IMonitorTask, HttpHealthCheck>();
        services.AddSingleton<IMonitorTask, Digest.DailyDigestCheck>();
        services.AddSingleton<Digest.IDigestContributor, Digest.ChangesDigest>();
        services.AddSingleton<Signals.ISignalSource, HealthCheckSignals>();
        services.AddSingleton<IResourceLinkProvider, PortalResourceLinks>();
        registrations[PluginRegistry.CoreId] = services.Skip(before).Select(d => d.ServiceType).ToList();

        foreach (var plugin in plugins.Enabled)
        {
            before = services.Count;
            plugin.ConfigureServices(services);
            foreach (var part in plugins.DisabledParts(plugin))
                part.RemoveFrom(services, before);
            registrations[plugin.Id] = services.Skip(before).Select(d => d.ServiceType).ToList();
        }

        services.AddSingleton(new PluginRegistry(registrations));
        return services;
    }
}
