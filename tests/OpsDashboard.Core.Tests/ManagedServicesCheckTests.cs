using OpsDashboard.Core.Explanations;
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

    private sealed class Fake : ICacheProvider, IRealtimeProvider
    {
        public bool CachesFail { get; init; }

        public string Provider => "azure";

        string ICacheProvider.SourceName => "Caches";

        string IRealtimeProvider.SourceName => "SignalR";

        Task<ProviderResult<IReadOnlyList<CacheInstance>>> ICacheProvider.ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            CachesFail
                ? throw new InvalidOperationException("no")
                : Task.FromResult(new ProviderResult<IReadOnlyList<CacheInstance>>([new("azure", "/caches/a b", "a b", "test") { NonTlsPortEnabled = true, Replicas = 0 }], []));

        Task<ProviderResult<IReadOnlyList<RealtimeService>>> IRealtimeProvider.ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<RealtimeService>>([new("azure", "/signalr/chat", "chat", "test") { Tier = "Free" }], []));

        public Task<ResourceMetrics> MetricsAsync(CacheInstance instance, TimeSpan window, CancellationToken cancellationToken) => Task.FromResult(ResourceMetrics.None);

        public Task<ResourceMetrics> MetricsAsync(RealtimeService service, TimeSpan window, CancellationToken cancellationToken) =>
            Task.FromResult(new ResourceMetrics(new Dictionary<string, MetricWindow> { [RealtimeMetrics.ServerLoad] = new(95, null) }));

        public Task<ProviderResult<IReadOnlyList<NegotiateStats>>> NegotiateAsync(IReadOnlyList<CloudScope> scopes, TimeSpan window, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<NegotiateStats>>([], []));

        public IReadOnlyList<string> Commands(CacheInstance instance) => [];

        public IReadOnlyList<string> Commands(RealtimeService service) => [];
    }
}
