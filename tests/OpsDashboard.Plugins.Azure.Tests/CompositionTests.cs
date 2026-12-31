using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core;
using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Plugins.Azure.Tests;

/// <summary>The core and the Azure plugin compose: every background check, rule and shared service resolves.</summary>
public sealed class CompositionTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    private ServiceProvider Build(params string[] offParts)
    {
        var plugins = new PluginCatalog([new LoadedPlugin("azure", "Azure", "", typeof(AzurePlugin).Assembly, new AzurePlugin(), true)], offParts);
        return new ServiceCollection().AddLogging().AddOpsDashboardCore(_db, plugins).BuildServiceProvider();
    }

    [Fact]
    public void Every_check_rule_and_shared_service_resolves()
    {
        using var services = Build();

        Assert.NotEmpty(services.GetServices<IMonitorTask>());
        Assert.Contains(services.GetServices<IExplanationRule>(), r => r is ErrorInsightRule);
        Assert.NotNull(services.GetRequiredService<ExplanationEngine>());
        Assert.NotNull(services.GetRequiredService<ChangeService>());
        Assert.NotNull(services.GetRequiredService<ServiceCatalogService>());
        Assert.True(services.GetRequiredService<Core.Telemetry.TelemetryService>().HasProviders);
        Assert.NotNull(services.GetRequiredService<Core.Timeline.TimelineService>());
        Assert.NotNull(services.GetRequiredService<Core.Digest.DigestService>());
        Assert.Contains(services.GetServices<IMonitorTask>(), t => t is Core.Digest.DailyDigestCheck);
        Assert.Contains(services.GetServices<IMonitorTask>(), t => t is LongBlindSpotCheck);
        Assert.Contains(services.GetServices<IMonitorTask>(), t => t is Core.Health.HttpHealthCheck);
        Assert.IsType<AzureExpiry>(Assert.Single(services.GetServices<Core.Expiry.IExpiryProvider>()));
        Assert.IsType<AzureMessaging>(Assert.Single(services.GetServices<Core.Messaging.IMessagingProvider>()));
        Assert.IsType<AzurePipelines>(Assert.Single(services.GetServices<Core.Pipelines.IPipelineProvider>()));
        Assert.IsType<AppServiceDeployments>(Assert.Single(services.GetServices<Core.Releases.IDeploymentHistoryProvider>()));
        Assert.IsType<AzureDevOps>(Assert.Single(services.GetServices<Core.Releases.ICiProvider>()));
        Assert.NotNull(services.GetRequiredService<Core.Releases.ReleaseService>());
        Assert.IsType<ContainerInsights>(Assert.Single(services.GetServices<Core.Providers.IClusterMonitoringProvider>()));
        Assert.IsType<AzureCost>(Assert.Single(services.GetServices<Core.Snapshots.ICostProvider>()));
        Assert.IsType<AzureSearch>(Assert.Single(services.GetServices<Core.Data.ISearchProvider>()));
        Assert.IsType<AzureBlobs>(Assert.Single(services.GetServices<Core.Data.IBlobProvider>()));
        Assert.IsType<AzureAlerts>(Assert.Single(services.GetServices<Core.Providers.IAlertProvider>()));
        Assert.Contains(services.GetServices<IErrorKnowledge>(), k => k is AzureHealthKnowledge);
        Assert.Equal(["Azure limits", "Azure Monitor metrics", "Health endpoints"], services.GetRequiredService<Core.Signals.SignalService>().Sources.Select(s => s.Name));
        Assert.Equal(
            ["Alerts fired", "Provider health", "Planned work", "Azure resource changes", "Azure configuration changes"],
            services.GetServices<Core.Providers.IChangeFeed>().Select(s => s.Name));

        var insights = services.GetRequiredService<ErrorInsightService>();
        Assert.Equal("Azure Cache for Redis", Assert.Single(insights.Diagnose("Timed out to c.redis.cache.windows.net:6380").Dependencies).Service);
    }

    [Fact]
    public void Message_queues_can_be_off_while_the_rest_of_azure_is_on()
    {
        using var services = Build("azure/messaging");

        Assert.Empty(services.GetServices<Core.Messaging.IMessagingProvider>());
        Assert.NotEmpty(services.GetServices<Core.Pipelines.IPipelineProvider>());
        var metrics = services.GetServices<Core.Signals.ISignalSource>().OfType<AzureMetricSignals>().Single().Metrics.Select(m => m.Id).ToList();
        Assert.DoesNotContain(metrics, m => m.Contains("servicebus") || m.Contains("eventhub"));
        Assert.Contains("metric.sql.cpu", metrics);
    }

    [Fact]
    public void Every_part_can_be_off_and_names_something_azure_registers()
    {
        var plugin = new AzurePlugin();
        var registered = new ServiceCollection();
        plugin.ConfigureServices(registered);
        Assert.All(plugin.Parts.SelectMany(p => p.Registers), t => Assert.Contains(registered, d => d.ServiceType == t || d.ImplementationType == t));

        using var services = Build([.. plugin.Parts.Select(p => PluginPart.KeyOf(plugin.Id, p.Id))]);
        Assert.NotEmpty(services.GetServices<IMonitorTask>());
        Assert.NotNull(services.GetRequiredService<Core.Timeline.TimelineService>());
        Assert.NotNull(services.GetRequiredService<Core.Digest.DigestService>());
        Assert.Empty(services.GetRequiredService<PluginCatalog>().NavItems);
        Assert.True(services.GetRequiredService<PluginCatalog>().IsSwitchedOff("Azure", typeof(Core.Providers.IKubernetesClusterProvider)));
    }

    [Fact]
    public void The_plugins_page_lists_what_azure_now_contributes()
    {
        using var services = Build();

        var labels = PluginCapabilities.Describe(services.GetRequiredService<PluginRegistry>().ServicesOf("azure")).Select(c => c.Label);

        Assert.Contains("Error knowledge", labels);
        Assert.Contains("Dependency lookup", labels);
        Assert.Contains("Application telemetry", labels);
        Assert.Contains("Timeline", labels);
        Assert.Contains("Expiry", labels);
        Assert.Contains("Message queues", labels);
        Assert.Contains("Background jobs", labels);
        Assert.Contains("Alerts", labels);
        Assert.Contains("Signals", labels);
        Assert.Contains("Deployment history", labels);
        Assert.Contains("Builds and commits", labels);
        Assert.Contains("Cluster monitoring", labels);
        Assert.Contains("Cost", labels);
        Assert.Contains("Search services", labels);
        Assert.Contains("File storage", labels);
    }
}
