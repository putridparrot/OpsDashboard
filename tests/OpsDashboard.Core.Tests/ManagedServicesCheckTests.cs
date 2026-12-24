using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Managed;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Tests;

/// <summary>The background check: which of the rules' problems become findings.</summary>
public class ManagedServicesCheckTests
{
    private static readonly EnvironmentDefinition Dev = new() { Name = "dev", Scopes = [new CloudScope("azure", ScopeKinds.Subscription, "s1")] };

    private static Task<MonitorResult> RunAsync(ManagedServicesService managed) =>
        new ManagedServicesCheck(managed).RunAsync(new MonitorContext([Dev], DateTimeOffset.UnixEpoch), TestContext.Current.CancellationToken);

    private static ManagedServicesService Managed(Fake fake) => new([fake], [fake], new ExplanationEngine(CommonRules.All), TimeProvider.System);

    [Fact]
    public async Task Warnings_and_errors_become_findings_but_information_does_not()
    {
        var managed = Managed(new Fake());

        var result = await RunAsync(managed);

        Assert.Equal(["azure//caches/a b/non-tls", "azure//signalr/chat/server-load"], result.Findings.Select(f => f.Key));
        var cache = result.Findings[0];
        Assert.Equal((Severity.Warning, "azure", "/caches/a b", "dev"), (cache.Severity, cache.Provider, cache.ResourceId, cache.EnvironmentName));
        Assert.Equal("redis?select=%2Fcaches%2Fa%20b", Assert.Single(cache.Evidence).Url);
        Assert.Equal("signalr?select=%2Fsignalr%2Fchat", Assert.Single(result.Findings[1].Evidence).Url);
        Assert.Contains(managed.LatestCaches!.Items.Single().Problems, p => p.Key == "no-replica"); // still on the page and the Overview
        Assert.Single(managed.LatestRealtime!.Items);
    }

    [Fact]
    public async Task A_list_that_fails_is_a_blind_spot_and_the_other_still_reports()
    {
        var result = await RunAsync(Managed(new Fake { CachesFail = true }));

        Assert.Equal(["azure//signalr/chat/server-load"], result.Findings.Select(f => f.Key));
        Assert.Equal(("Caches", "dev"), (Assert.Single(result.BlindSpots).Source, result.BlindSpots[0].What));
    }

    [Fact]
    public async Task Metrics_that_cannot_be_read_are_one_blind_spot_which_names_the_environment()
    {
        var managed = Managed(new Fake { Caches = 5, CacheMetrics = () => throw new HttpRequestException("no", null, System.Net.HttpStatusCode.Forbidden) });

        var result = await RunAsync(managed);

        var spot = Assert.Single(result.BlindSpots);
        Assert.Equal(("Caches", "dev: metrics"), (spot.Source, spot.What));
        Assert.EndsWith("(a b, cache 1, cache 2 and 2 more)", spot.Reason);
        Assert.NotNull(spot.Explanation);
        Assert.Equal(5, managed.LatestCaches!.Items.Count); // still listed, and their settings still judged
        Assert.Contains(result.Findings, f => f.Key == "azure//caches/a b/non-tls");
    }

    [Fact]
    public async Task Metrics_read_in_part_are_used_and_the_rest_is_a_blind_spot()
    {
        var part = new ResourceMetrics(new Dictionary<string, MetricWindow> { [Core.Managed.CacheMetrics.UsedMemoryPercent] = new(95, null) }) { Failure = new HttpRequestException("busy", null, System.Net.HttpStatusCode.TooManyRequests) };

        var result = await RunAsync(Managed(new Fake { CacheMetrics = () => part }));

        Assert.Contains(result.Findings, f => f.Key == "azure//caches/a b/memory-full");
        Assert.Equal("dev: metrics", Assert.Single(result.BlindSpots).What);
    }

    [Fact]
    public async Task A_timeout_reading_metrics_does_not_fail_the_check() =>
        Assert.Single((await RunAsync(Managed(new Fake { CacheMetrics = () => throw new TaskCanceledException("timed out") }))).BlindSpots);

    [Fact]
    public async Task A_finding_stays_open_while_its_metrics_cannot_be_read()
    {
        var full = new ResourceMetrics(new Dictionary<string, MetricWindow> { [CacheMetrics.UsedMemoryPercent] = new(95, null) });
        var open = FindingReconciler.Reconcile("c", [], (await RunAsync(Managed(new Fake { CacheMetrics = () => full }))).Findings, DateTimeOffset.UnixEpoch);
        Assert.Contains(open, f => f.Key == "c/azure//caches/a b/memory-full");

        var blind = await RunAsync(Managed(new Fake { CacheMetrics = () => throw new HttpRequestException("no") }));
        var changed = FindingReconciler.Reconcile("c", open, blind.Findings, DateTimeOffset.UnixEpoch.AddDays(1), new ReconcileOptions { BlindSpots = blind.BlindSpots, EnvironmentNames = ["dev", "prod"] });

        Assert.DoesNotContain(changed, f => f.Status == FindingStatus.Cleared);
    }

    private sealed class Fake : ICacheProvider, IRealtimeProvider
    {
        public bool CachesFail { get; init; }

        public int Caches { get; init; } = 1;

        public Func<ResourceMetrics> CacheMetrics { get; init; } = () => ResourceMetrics.None;

        public string Provider => "azure";

        string ICacheProvider.SourceName => "Caches";

        string IRealtimeProvider.SourceName => "SignalR";

        Task<ProviderResult<IReadOnlyList<CacheInstance>>> ICacheProvider.ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            CachesFail
                ? throw new InvalidOperationException("no")
                : Task.FromResult(new ProviderResult<IReadOnlyList<CacheInstance>>([
                    new("azure", "/caches/a b", "a b", "test") { NonTlsPortEnabled = true, Replicas = 0 },
                    .. Enumerable.Range(1, Caches - 1).Select(i => new CacheInstance("azure", $"/caches/{i}", $"cache {i}", "test")),
                ], []));

        Task<ProviderResult<IReadOnlyList<RealtimeService>>> IRealtimeProvider.ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<RealtimeService>>([new("azure", "/signalr/chat", "chat", "test") { Tier = "Free" }], []));

        public Task<ResourceMetrics> MetricsAsync(CacheInstance instance, TimeSpan window, CancellationToken cancellationToken) => Task.FromResult(CacheMetrics());

        public Task<ResourceMetrics> MetricsAsync(RealtimeService service, TimeSpan window, CancellationToken cancellationToken) =>
            Task.FromResult(new ResourceMetrics(new Dictionary<string, MetricWindow> { [RealtimeMetrics.ServerLoad] = new(95, null) }));

        public Task<ProviderResult<IReadOnlyList<NegotiateStats>>> NegotiateAsync(IReadOnlyList<CloudScope> scopes, TimeSpan window, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<NegotiateStats>>([], []));

        public IReadOnlyList<string> Commands(CacheInstance instance) => [];

        public IReadOnlyList<string> Commands(RealtimeService service) => [];
    }
}
