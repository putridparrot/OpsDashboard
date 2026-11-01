using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class DesktopTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    private static Finding Open(string key, Severity severity) =>
        FindingReconciler.Reconcile("c", [], [new FindingReport(key, severity, key, "d")], T0).Single();

    [Fact]
    public void Only_newly_opened_errors_and_criticals_are_notified()
    {
        var known = Open("known", Severity.Error);
        var fresh = Open("fresh", Severity.Critical);
        var warning = Open("warning", Severity.Warning);

        var alerts = FindingAlerts.NewlyOpened(new HashSet<string> { known.Key }, [known, fresh, warning]);

        Assert.Equal([fresh.Key], alerts.Select(f => f.Key));
    }

    [Fact]
    public void Status_names_the_count_and_worst_severity()
    {
        Assert.Equal(new DesktopStatus(0, null, "Nothing open"), FindingAlerts.Status([]));

        var status = FindingAlerts.Status([Open("a", Severity.Warning), Open("b", Severity.Critical)]);
        Assert.Equal((2, Severity.Critical), (status.OpenCount, status.Worst));
        Assert.Contains("worst: Critical", status.Summary);
    }

    [Fact]
    public void Plugin_settings_round_trip_and_default_when_missing()
    {
        var service = new SettingsService(new SettingsStore(_db));
        Assert.Empty(service.Plugin<SamplePluginSettings>("sample").Names);

        service.UpdatePlugin<SamplePluginSettings>("sample", s => s.Names.Add("a"));

        Assert.Equal(["a"], new SettingsService(new SettingsStore(_db)).Plugin<SamplePluginSettings>("sample").Names);
    }

    [Fact]
    public void Theme_and_tray_settings_survive_export_and_import()
    {
        var settings = new AppSettings { Theme = ThemeChoice.Dark, Desktop = new DesktopSettings { CloseToTray = true } };

        var imported = SettingsTransfer.Import(SettingsTransfer.Export(settings)).Settings!;

        Assert.Equal(ThemeChoice.Dark, imported.Theme);
        Assert.True(imported.Desktop.CloseToTray);
        Assert.True(imported.Desktop.MinimizeToTray);
    }

    private sealed class SamplePluginSettings
    {
        public List<string> Names { get; set; } = [];
    }
}
