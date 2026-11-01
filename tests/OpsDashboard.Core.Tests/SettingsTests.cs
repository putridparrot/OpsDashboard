using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Export_then_import_round_trips()
    {
        var settings = new AppSettings { Environments = [Env("prod", Scope("s1"))], DisabledPlugins = ["x"] };

        var result = SettingsTransfer.Import(SettingsTransfer.Export(settings));

        Assert.True(result.Succeeded);
        Assert.Equal("prod", result.Settings!.Environments.Single().Name);
        Assert.Equal(Scope("s1"), result.Settings.Environments.Single().Scopes.Single());
        Assert.Equal(["x"], result.Settings.DisabledPlugins);
    }

    [Fact]
    public void Import_rejects_invalid_json() =>
        Assert.False(SettingsTransfer.Import("{ not json").Succeeded);

    [Fact]
    public void Import_rejects_duplicate_and_missing_names()
    {
        var settings = new AppSettings { Environments = [Env("prod"), Env("PROD"), Env(" ")] };

        var result = SettingsTransfer.Import(SettingsTransfer.Export(settings));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Contains("has no name"));
        Assert.Contains(result.Errors, e => e.Contains("More than one environment is called"));
    }

    [Fact]
    public void Import_rejects_settings_from_a_newer_version()
    {
        var result = SettingsTransfer.Import(SettingsTransfer.Export(new AppSettings { Version = AppSettings.CurrentVersion + 1 }));

        Assert.False(result.Succeeded);
    }

    [Fact]
    public void Saved_settings_persist_across_service_instances()
    {
        new SettingsService(new SettingsStore(_db)).Save(new AppSettings { Environments = [Env("prod")] });

        Assert.Equal("prod", new SettingsService(new SettingsStore(_db)).Current.Environments.Single().Name);
    }

    [Fact]
    public void No_selection_means_every_environment()
    {
        var service = new SettingsService(new SettingsStore(_db));
        service.Save(new AppSettings { Environments = [Env("dev"), Env("prod")] });

        Assert.Equal(2, service.SelectedEnvironments().Count);
    }

    [Fact]
    public void Selection_of_removed_environments_is_dropped_on_save()
    {
        var dev = Env("dev");
        var prod = Env("prod");
        var service = new SettingsService(new SettingsStore(_db));
        service.Save(new AppSettings { Environments = [dev, prod], SelectedEnvironments = [dev.Id] });
        Assert.Equal("dev", service.SelectedEnvironments().Single().Name);

        service.Update(s => s.Environments.RemoveAll(e => e.Id == dev.Id));

        Assert.Empty(service.Current.SelectedEnvironments);
        Assert.Equal("prod", service.SelectedEnvironments().Single().Name);
    }

    [Fact]
    public void Findings_survive_a_round_trip_through_the_store()
    {
        var store = new FindingStore(_db);
        var finding = FindingReconciler.Reconcile("c", [], [new FindingReport("k", Severity.Error, "t", "d") { Explanation = Why() }], T0).Single();

        store.Save([finding]);
        var loaded = store.Get(finding.Key)!;

        Assert.Equal(finding.Title, loaded.Title);
        Assert.Equal(finding.Explanation!.RuleId, loaded.Explanation!.RuleId);
        Assert.Equal(finding.Explanation.Command, loaded.Explanation.Command);
        Assert.Equal(finding.Explanation.WhatToCheck, loaded.Explanation.WhatToCheck);
        Assert.Single(store.ForCheck("c"));
        Assert.Empty(store.ForCheck("other"));
    }
}
