using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Health;
using OpsDashboard.Plugins.Telemetry;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class PluginPartTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    private static PluginCatalog Catalog(params string[] offParts)
    {
        IOpsPlugin[] plugins = [new HealthPlugin(), new TelemetryPlugin()];
        return new PluginCatalog(plugins.Select(p => new LoadedPlugin(p.Id, p.Name, "", p.GetType().Assembly, p, true)).ToList(), offParts);
    }

    private ServiceProvider Build(PluginCatalog plugins) =>
        new ServiceCollection().AddLogging().AddOpsDashboardCore(_db, plugins).BuildServiceProvider();

    [Fact]
    public void A_part_thats_off_checks_nothing_and_has_no_page()
    {
        var plugins = Catalog("health/messaging");
        using var services = Build(plugins);

        Assert.DoesNotContain(services.GetServices<IMonitorTask>(), t => t is MessagingCheck);
        Assert.Contains(services.GetServices<IMonitorTask>(), t => t is ExpiryCheck);
        Assert.DoesNotContain(plugins.NavItems, n => n.Href == "messaging");
        Assert.Contains(plugins.NavItems, n => n.Href == "jobs");
        Assert.False(plugins.IsPartOn("health", "messaging"));
    }

    [Fact]
    public void Every_part_names_things_its_plugin_registers_and_pages_it_has()
    {
        foreach (var plugin in Catalog().Enabled)
        {
            var services = new ServiceCollection();
            plugin.ConfigureServices(services);
            foreach (var part in plugin.Parts)
            {
                Assert.All(part.Registers, t => Assert.Contains(services, d => d.ServiceType == t || d.ImplementationType == t));
                Assert.All(part.Pages, href => Assert.Contains(plugin.NavItems, n => n.Href == href));
            }
        }
    }

    [Fact]
    public void Everything_resolves_with_every_part_off()
    {
        var all = Catalog();
        using var services = Build(Catalog([.. all.Enabled.SelectMany(p => p.Parts.Select(x => PluginPart.KeyOf(p.Id, x.Id)))]));

        Assert.NotEmpty(services.GetServices<IMonitorTask>());
        Assert.NotNull(services.GetRequiredService<DigestService>());
        Assert.NotNull(services.GetRequiredService<MessagingService>());
    }

    [Theory]
    [InlineData(true, FindingStatus.Cleared)]
    [InlineData(false, FindingStatus.Open)]
    public void Findings_of_a_check_thats_gone_are_cleared_unless_clearing_is_off(bool autoClear, FindingStatus expected)
    {
        var settings = new SettingsService(new SettingsStore(_db));
        settings.Update(s => s.Findings.AutoClear = autoClear);
        var findings = new FindingService(new FindingStore(_db), new ManualTime(T0), settings);
        findings.ApplyCheckResult("gone", [new FindingReport("a", Severity.Error, "A", "")]);
        findings.ApplyCheckResult("here", [new FindingReport("b", Severity.Error, "B", "")]);

        findings.ClearWithoutCheck(["here"]);

        Assert.Equal(expected, findings.Get("gone/a")!.Status);
        Assert.Equal(FindingStatus.Open, findings.Get("here/b")!.Status);
    }

    [Fact]
    public void Blind_spots_of_a_check_thats_gone_are_forgotten()
    {
        var history = new BlindSpotHistory(new DocumentStore(_db));
        foreach (var id in new[] { "gone", "here" })
            history.Record(new CheckRun(id, id, T0, TimeSpan.Zero, true, 0, [new BlindSpot("Service Bus", "a queue", "No access.")]));

        history.Keep(["here"]);

        Assert.Equal("here", Assert.Single(history.All()).CheckId);
    }

    [Fact]
    public void Parts_and_the_menu_survive_export_and_import()
    {
        var settings = new AppSettings { DisabledParts = ["azure/messaging"] };
        settings.Menu.Hidden.Add("signalr");

        var imported = SettingsTransfer.Import(SettingsTransfer.Export(settings)).Settings!;

        Assert.Equal(["azure/messaging"], imported.DisabledParts);
        Assert.Equal(["signalr"], imported.Menu.Hidden);
        Assert.Null(imported.Menu.Groups);
        Assert.Empty(SettingsTransfer.Import("{}").Settings!.DisabledParts);
    }
}
