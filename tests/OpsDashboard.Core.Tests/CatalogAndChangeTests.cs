using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Services;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class ServiceCatalogTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    private ServiceCatalogService Catalog() => new(new SettingsService(new SettingsStore(_db)));

    [Fact]
    public void Finds_a_service_by_name_or_alias_ignoring_case()
    {
        var catalog = Catalog();
        catalog.Save(new ServiceInfo { Name = "orders-api", Aliases = ["orders"], Owner = "Sam" });

        Assert.Equal("Sam", catalog.Find("ORDERS-API")?.Owner);
        Assert.Equal("Sam", catalog.Find("Orders")?.Owner);
        Assert.Null(catalog.Find("billing"));
        Assert.Null(catalog.Find(null));
    }

    [Fact]
    public void Saving_replaces_the_entry_with_the_same_id_and_survives_a_restart()
    {
        var catalog = Catalog();
        var entry = new ServiceInfo { Name = "orders-api", Team = "Checkout" };
        catalog.Save(entry);
        var edited = ServiceCatalogService.Copy(catalog.Find("orders-api"))!;
        edited.Team = "Payments";
        catalog.Save(edited);

        var reopened = Catalog();
        Assert.Equal("Payments", Assert.Single(reopened.All()).Team);
    }

    [Fact]
    public void Edits_only_apply_when_saved()
    {
        var catalog = Catalog();
        catalog.Save(new ServiceInfo { Name = "orders-api", Team = "Checkout" });

        ServiceCatalogService.Copy(catalog.Find("orders-api"))!.Team = "Changed";

        Assert.Equal("Checkout", catalog.Find("orders-api")!.Team);
    }

    [Fact]
    public void Hiding_a_service_without_an_entry_adds_one_and_covers_its_aliases()
    {
        var catalog = Catalog();
        catalog.Save(new ServiceInfo { Name = "orders-api", Aliases = ["orders"] });

        catalog.SetHidden("dev-laptop", true);
        catalog.SetHidden("orders-api", true);
        catalog.SetHidden("orders-api", false);

        Assert.Equal(["dev-laptop"], catalog.HiddenNames());
        Assert.Equal(2, catalog.All().Count);

        catalog.SetHidden("orders", true);
        Assert.True(catalog.IsHidden("orders-api"));
        Assert.Contains("orders", catalog.HiddenNames());
    }

    [Fact]
    public void A_service_needs_a_name() =>
        Assert.Throws<ArgumentException>(() => Catalog().Save(new ServiceInfo { Name = " " }));

    [Fact]
    public void The_catalogue_is_exported_and_a_nameless_entry_is_rejected_on_import()
    {
        var settings = new AppSettings { Services = [new ServiceInfo { Name = "orders-api", Owner = "Sam", Target = new ServiceTarget { AvailabilityPercent = 99.5 } }] };

        var result = SettingsTransfer.Import(SettingsTransfer.Export(settings));
        Assert.Equal(99.5, Assert.Single(result.Settings!.Services).Target!.AvailabilityPercent);

        settings.Services.Add(new ServiceInfo { Name = "" });
        Assert.Contains(SettingsTransfer.Import(SettingsTransfer.Export(settings)).Errors, e => e.Contains("no name"));
    }

    [Fact]
    public void Ownership_is_anything_beyond_a_name()
    {
        Assert.False(new ServiceInfo { Name = "a", Hidden = true }.HasOwnership);
        Assert.True(new ServiceInfo { Name = "a", Runbook = "https://wiki/x" }.HasOwnership);
        Assert.True(new ServiceInfo { Name = "a", Links = [new("Dash", "https://x")] }.HasOwnership);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(99.5, null, true)]
    [InlineData(100.0, null, false)]
    [InlineData(null, 500.0, true)]
    public void A_target_is_set_when_it_asks_for_something(double? availability, double? latency, bool set) =>
        Assert.Equal(set, new ServiceTarget { AvailabilityPercent = availability, LatencyMs = latency }.IsSet);
}

public sealed class HiddenServiceTests
{
    private static ServiceNode Node(string name, ServiceKind kind = ServiceKind.Service) =>
        new(name, name, kind, "azure", new TrafficStats(10, 0, 100), new TrafficStats(10, 0, 100));

    private static ServiceEdge Edge(string from, string to) =>
        new(from, to, "HTTP", "azure", new TrafficStats(10, 0, 100), new TrafficStats(10, 0, 100));

    [Fact]
    public void Hidden_services_and_their_calls_are_left_off_but_dependencies_never_are()
    {
        var map = new ServiceMap(
            [Node("orders"), Node("dev-laptop"), Node("sql", ServiceKind.Database)],
            [Edge("orders", "sql"), Edge("dev-laptop", "sql"), Edge("dev-laptop", "orders")],
            TimeSpan.FromHours(1));

        var visible = map.WithoutHidden(new HashSet<string>(["DEV-LAPTOP", "sql"], StringComparer.OrdinalIgnoreCase));

        Assert.Equal(["orders", "sql"], visible.Nodes.Select(n => n.Name));
        Assert.Equal("orders", Assert.Single(visible.Edges).From);
    }

    [Fact]
    public void Nothing_hidden_returns_the_same_map()
    {
        var map = new ServiceMap([Node("orders")], [], TimeSpan.FromHours(1));

        Assert.Same(map, map.WithoutHidden(new HashSet<string>()));
        Assert.Same(map, map.WithoutHidden(new HashSet<string>(["other"])));
    }
}

public sealed class ChangeServiceTests
{
    private static readonly ExplanationEngine Explanations = new(CommonRules.All);

    private sealed class Source(string name, Func<ChangeQuery, IReadOnlyList<ChangeEvent>> changes) : IChangeSource
    {
        public string Name => name;

        public Task<ProviderResult<IReadOnlyList<ChangeEvent>>> GetChangesAsync(ChangeQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<ChangeEvent>>(changes(query), []));
    }

    [Fact]
    public void Merges_sources_newest_first_within_the_range_and_a_failing_source_is_a_blind_spot()
    {
        var service = new ChangeService(
        [
            new Source("Deployments", _ => [new(T0.AddHours(-1), "orders 1.2", ChangeKind.Deployment, "Deployments"), new(T0.AddDays(-2), "too old", ChangeKind.Deployment, "Deployments")]),
            new Source("Resources", _ => [new(T0.AddMinutes(-10), "sql firewall changed", ChangeKind.Infrastructure, "Resources")]),
            new Source("Broken", _ => throw new TimeoutException("slow")),
        ], Explanations);

        var result = service.BeforeAsync(T0, TimeSpan.FromHours(6), [Env("prod")], CancellationToken.None).Result;

        Assert.Equal(["sql firewall changed", "orders 1.2"], result.Changes.Select(c => c.Title));
        var gap = Assert.Single(result.BlindSpots);
        Assert.Equal(("Broken", "core.timeout"), (gap.Source, gap.Explanation!.RuleId));
    }
}
