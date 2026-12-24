using System.Collections.Concurrent;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Kubernetes.Analysis;
using OpsDashboard.Plugins.Kubernetes.Clusters;
using OpsDashboard.Plugins.Kubernetes.Logs;
using OpsDashboard.Plugins.Kubernetes.Snapshots;
using static OpsDashboard.Plugins.Kubernetes.Tests.K;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

/// <summary>Builders for what a cloud's monitoring recorded.</summary>
internal static class M
{
    public static readonly KubernetesCluster Aks = new("cloud", "/clusters/aks", "aks", "Cloud") { Context = "aks", EnvironmentName = "prod", MonitoringSource = "Insights" };

    public static MonitoredContainer Row(string pod, string controller = "web-7d9f8c6b5", string kind = "ReplicaSet", string state = "running", string reason = "", double seenMinutesAgo = 2) =>
        new(Ns, pod, "app", Now.AddMinutes(-seenMinutesAgo))
        {
            PodUid = pod, ControllerKind = kind, ControllerName = controller, Node = "node-1", PodStatus = "Running", State = state, Reason = reason,
            PodCreated = Now.AddHours(-3), Started = Now.AddHours(-3), Image = "shop/web:1.0",
        };

    public static MonitoredNode Node(string name = "node-1", params string[] conditions) => new(name, conditions.Length == 0 ? ["Ready"] : conditions, "v1.33.2", Now.AddMinutes(-2));

    public static MonitoredEvent Event(string reason, string kind, string name, string message, int count = 1, double minutesAgo = 5) =>
        new(Ns, kind, name, "Warning", reason, message, count, Now.AddMinutes(-minutesAgo - 10), Now.AddMinutes(-minutesAgo));

    public static MonitoredDeployment Replicas(string name, int desired, int ready, int? updated = null) => new(Ns, name, desired, ready, updated ?? desired, ready, Now.AddDays(-9), Now.AddMinutes(-2));

    public static MonitoredCluster Data(IReadOnlyList<MonitoredContainer> rows, IReadOnlyList<MonitoredEvent>? events = null, IReadOnlyList<MonitoredNode>? nodes = null) => new(rows, nodes ?? [Node()], events ?? []);

    public static ClusterSnapshot Map(MonitoredCluster data, Func<string, bool>? inScope = null) => MonitoringMapper.Map(Aks, data, inScope ?? NamespaceScope.For(null), Now);

    public static IReadOnlyList<KubeProblem> Problems(MonitoredCluster data) => KubeAnalyzer.Analyze(Map(data), Now);
}

public class MonitoringMapperTests
{
    [Fact]
    public void A_healthy_cluster_has_workloads_and_no_problems()
    {
        var s = M.Map(M.Data([M.Row("web-7d9f8c6b5-a"), M.Row("web-7d9f8c6b5-b"), M.Row("db-0", "db", "StatefulSet"), M.Row("agent-x", "agent", "DaemonSet"), M.Row("loose", "", "")]));
        var problems = KubeAnalyzer.Analyze(s, Now);

        Assert.Empty(problems);
        Assert.Equal(["DaemonSet shop/agent 1/1", "StatefulSet shop/db 1/1", "Deployment shop/web 2/2"], Workloads.Build(s, problems).Select(w => $"{w.Ref} {w.Ready}/{w.Desired}"));
        Assert.Equal([Ns], s.AllNamespaces);
        Assert.Equal(("Insights", Now.AddMinutes(-2)), (s.Monitoring!.Name, s.Monitoring.DataAt));
    }

    [Fact]
    public void A_crash_loop_is_found_and_never_given_an_exit_code_that_was_not_recorded()
    {
        var crash = Assert.Single(M.Problems(M.Data([M.Row("db-0", "db", "StatefulSet", "waiting", "CrashLoopBackOff") with { Restarts = 9, LastReason = "Error", LastFinished = Now.AddMinutes(-3) }])),
            p => p.Why.RuleId == "k8s.crash-loop");

        Assert.Equal((Severity.Error, new WorkloadRef("StatefulSet", Ns, "db")), (crash.Severity, crash.Workload));
        Assert.Contains("reason \"Error\"", crash.Detail);
        Assert.Contains("isn't recorded", crash.Detail);
        Assert.DoesNotContain("exit code -", crash.Detail);
        Assert.DoesNotContain("exits successfully", crash.Why.LikelyCause);
    }

    [Fact]
    public void An_oom_kill_does_not_claim_there_is_no_memory_limit()
    {
        var oom = Assert.Single(M.Problems(M.Data([M.Row("web-7d9f8c6b5-a") with { Restarts = 1, LastReason = "OOMKilled", LastFinished = Now.AddMinutes(-10) }])));

        Assert.Equal("k8s.oom-killed", oom.Why.RuleId);
        Assert.Contains("not recorded by Insights", oom.Detail);
    }

    [Fact]
    public void Image_and_scheduling_problems_take_their_reason_and_image_from_the_events()
    {
        var problems = M.Problems(M.Data(
            [
                M.Row("web-7d9f8c6b5-a", state: "waiting", reason: "ImagePullBackOff") with { Image = "", PodStatus = "Pending" },
                M.Row("big-6a7b8c9d5-x", "big-6b7b8c9d5") with { Container = "", State = "", Node = "", PodStatus = "Pending", Image = "" },
            ],
            [
                M.Event("Failed", "Pod", "web-7d9f8c6b5-a", "Failed to pull image \"shop/web:9.9\": manifest unknown"),
                M.Event("FailedScheduling", "Pod", "big-6a7b8c9d5-x", "0/3 nodes are available: 3 Insufficient memory."),
            ]));

        Assert.Contains("shop/web:9.9 doesn't exist", Assert.Single(problems, p => p.Why.RuleId == "k8s.image-pull").Why.LikelyCause);
        Assert.Contains("Insufficient memory", Assert.Single(problems, p => p.Why.RuleId == "k8s.unschedulable").Detail);
    }

    [Fact]
    public void Pods_that_have_gone_are_left_out_and_a_replaced_pod_counts_once()
    {
        var s = M.Map(M.Data(
        [
            M.Row("web-7d9f8c6b5-a"),
            M.Row("web-7d9f8c6b5-gone", state: "waiting", reason: "CrashLoopBackOff", seenMinutesAgo: 30),
            M.Row("db-0", "db", "StatefulSet", "terminated", "Error", seenMinutesAgo: 4) with { PodUid = "old" },
            M.Row("db-0", "db", "StatefulSet") with { PodUid = "new", PodCreated = Now.AddMinutes(-3) },
        ]));

        Assert.Equal(["db-0", "web-7d9f8c6b5-a"], s.Pods.Select(p => p.Metadata.Name).Order());
        Assert.Equal("new", s.Pods.Single(p => p.Metadata.Name == "db-0").Metadata.Uid);
        Assert.Empty(KubeAnalyzer.Analyze(s, Now));
    }

    [Fact]
    public void A_pods_story_leaves_out_when_it_was_scheduled_as_that_is_not_recorded()
    {
        var pod = Assert.Single(M.Map(M.Data([M.Row("web-7d9f8c6b5-a")])).Pods);

        Assert.DoesNotContain(PodStory.Build(pod, []), s => s.Text.StartsWith("Scheduled"));
        Assert.Equal("node-1", pod.Spec.NodeName);
    }

    [Fact]
    public void Old_or_missing_data_is_an_error_rather_than_a_healthy_cluster()
    {
        var old = M.Data([M.Row("web-7d9f8c6b5-a", seenMinutesAgo: 60)], nodes: []);

        Assert.Contains("too long ago", Assert.Throws<ExplainedException>(() => M.Map(old)).Explanation.LikelyCause);
        Assert.Contains("nothing recorded", Assert.Throws<ExplainedException>(() => M.Map(M.Data([], nodes: []))).Explanation.LikelyCause);
        Assert.NotEmpty(M.Map(M.Data([M.Row("web-7d9f8c6b5-a", seenMinutesAgo: 31)], nodes: [])).Pods); // the slowest collection is every 30 minutes
    }

    [Fact]
    public void A_finished_init_container_does_not_make_its_pod_unready()
    {
        var s = M.Map(M.Data([M.Row("web-7d9f8c6b5-a"), M.Row("web-7d9f8c6b5-a", state: "terminated", reason: "Completed") with { Container = "migrate" }]));

        var pod = Assert.Single(s.Pods);
        Assert.Equal("app", Assert.Single(pod.Spec.Containers).Name);
        Assert.Equal("migrate", Assert.Single(pod.Spec.InitContainers).Name);
        Assert.Equal((1, 1), Workloads.Build(s, []).Select(w => (w.Ready, w.Desired)).Single());
    }

    [Fact]
    public void Recorded_replica_counts_show_missing_pods_and_idle_deployments()
    {
        var data = M.Data([M.Row("web-7d9f8c6b5-a")]) with
        {
            Deployments = [M.Replicas("web", 4, 1), M.Replicas("nearly", 4, 3), M.Replicas("idle", 0, 0)],
            Autoscalers = [new(Ns, "web", "Deployment", "web", 2, 4, 4, Now.AddMinutes(-2))],
        };

        Assert.Equal(["k8s.hpa-at-max", "k8s.unavailable"], M.Problems(data).Select(p => p.Why.RuleId).Order());
        Assert.Contains("1 of 4", M.Problems(data).Single(p => p.Why.RuleId == "k8s.unavailable").Detail);
        Assert.Equal(Health.Idle, Workloads.Build(M.Map(data), []).Single(w => w.Ref.Name == "idle").Health);
    }

    [Fact]
    public void Mixed_images_are_only_reported_when_it_is_known_that_no_rollout_is_running()
    {
        MonitoredContainer[] rows = [M.Row("web-7d9f8c6b5-a"), M.Row("web-5c4b7f9d8-b", "web-5c4b7f9d8") with { Image = "shop/web:2.0" }, M.Row("db-0", "db", "StatefulSet"), M.Row("db-1", "db", "StatefulSet") with { Image = "db:2" }];

        Assert.Empty(M.Problems(M.Data(rows)));
        Assert.Empty(M.Problems(M.Data(rows) with { Deployments = [M.Replicas("web", 2, 2, updated: 1)] }));
        Assert.Equal("k8s.mixed-images", Assert.Single(M.Problems(M.Data(rows) with { Deployments = [M.Replicas("web", 2, 2)] })).Why.RuleId);
        Assert.Empty(M.Problems(M.Data([rows[0], rows[1] with { Image = "" }]) with { Deployments = [M.Replicas("web", 2, 2)] }));
    }

    [Fact]
    public void The_latest_run_of_a_scheduled_job_decides_whether_it_failed()
    {
        MonitoredContainer Run(string job, string status, double hoursAgo) => M.Row($"{job}-x", job, "Job", "terminated", status == "Failed" ? "Error" : "Completed") with { PodStatus = status, PodCreated = Now.AddHours(-hoursAgo) };

        var problem = Assert.Single(M.Problems(M.Data([Run("report-29123456", "Succeeded", 25), Run("report-29124896", "Failed", 1), Run("once", "Failed", 1)])));

        Assert.Equal(("k8s.cronjob-failed", "report"), (problem.Why.RuleId, problem.ObjectName));
        Assert.Empty(M.Problems(M.Data([Run("report-29123456", "Failed", 25), Run("report-29124896", "Succeeded", 1)])));
    }

    [Fact]
    public void Evictions_and_node_conditions_are_read()
    {
        var problems = M.Problems(M.Data(
            [M.Row("web-7d9f8c6b5-a", state: "terminated", reason: "Error") with { PodStatus = "Failed" }],
            [M.Event("Evicted", "Pod", "web-7d9f8c6b5-a", "The node was low on resource: memory.")],
            [M.Node("good"), M.Node("tight", "MemoryPressure", "Ready"), M.Node("down", "DiskPressure")]));

        Assert.Equal(["k8s.evicted", "k8s.node-not-ready", "k8s.node-pressure", "k8s.node-pressure"], problems.Select(p => p.Why.RuleId).Order());
        Assert.Equal("down", problems.Single(p => p.Why.RuleId == "k8s.node-not-ready").ObjectName);
    }

    [Fact]
    public void Unwatched_namespaces_are_left_out_but_can_still_be_picked()
    {
        var s = M.Map(M.Data([M.Row("web-7d9f8c6b5-a"), M.Row("dns-7d9f8c6b5-a", "dns-7d9f8c6b5", state: "waiting", reason: "CrashLoopBackOff") with { Namespace = "kube-system" }]));

        Assert.Equal(["kube-system", Ns], s.AllNamespaces);
        Assert.Equal([Ns], s.Namespaces);
        Assert.Empty(KubeAnalyzer.Analyze(s, Now));
    }

    [Fact]
    public void An_event_keeps_its_id_as_its_count_grows_so_the_archive_holds_it_once()
    {
        using var db = LocalDatabase.InMemory();
        var archive = new EventArchive(db);
        var e = M.Event("BackOff", "Pod", "web-7d9f8c6b5-a", "Back-off restarting", 3);
        archive.Save("k", M.Map(M.Data([M.Row("web-7d9f8c6b5-a")], [e])).Events);
        archive.Save("k", M.Map(M.Data([M.Row("web-7d9f8c6b5-a")], [e with { Count = 7, LastSeen = Now }, e with { FirstSeen = Now.AddHours(-5), Message = "Other" }])).Events);

        Assert.Equal([1, 1], archive.Recent(["k"], Now.AddDays(-1)).GroupBy(x => x.Message).Select(g => g.Count()));
        Assert.Contains(archive.Recent(["k"], Now.AddDays(-1)), x => x.Count == 7);
    }
}

public sealed class MonitoringFallbackTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();
    private readonly SettingsService _settings;
    private readonly FakeCloud _cloud = new();
    private readonly ClusterMonitoring _monitoring;
    private readonly KubeClientFactory _clients;
    private readonly KubernetesService _service;
    private readonly ExplanationEngine _engine = new([]);
    private readonly EnvironmentDefinition _prod = new() { Name = "prod", Scopes = [new CloudScope("cloud", ScopeKinds.Subscription, "s", "s")] };

    public MonitoringFallbackTests()
    {
        _settings = new SettingsService(new SettingsStore(_db));
        _monitoring = new ClusterMonitoring([_cloud], _settings, _engine, new Clock());
        _clients = new KubeClientFactory([_cloud]);
        _service = new KubernetesService(new ClusterDirectory([_cloud], _engine, new Clock()), new SnapshotService(_clients, _settings, _engine, new Clock()), _monitoring, new EventArchive(_db), _engine, _settings, new Clock());
    }

    public void Dispose()
    {
        _clients.Dispose();
        _db.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void Choose(ClusterSource source) => _settings.UpdatePlugin<KubernetesSettings>(KubernetesPlugin.PluginId, s => s.Sources[ClusterKeys.Of(M.Aks)] = source);

    [Fact]
    public async Task When_the_api_fails_monitoring_stands_in_and_says_why()
    {
        var view = await _service.ClusterAsync(M.Aks, Ct);

        Assert.Null(view.Error);
        Assert.Contains(view.Problems, p => p.Why.RuleId == "k8s.crash-loop");
        Assert.Equal("test.no-api", view.Snapshot!.Monitoring!.ApiProblem!.RuleId);
        var spot = Assert.Single(view.Snapshot.BlindSpots);
        var finding = new Finding { Key = "k", CheckId = "kubernetes.problems", Title = "Rollout stuck", Detail = "", Severity = Severity.Error, FirstSeen = Now, LastSeen = Now, EnvironmentName = "prod" };
        var options = new ReconcileOptions { BlindSpots = [spot], EnvironmentNames = ["prod", "dev"] };
        Assert.True(options.Protects(finding)); // a stuck rollout only the API shows isn't cleared
        Assert.False(options.Protects(finding with { EnvironmentName = "dev" }));
    }

    [Fact]
    public async Task Choosing_monitoring_never_touches_the_api_and_is_not_a_blind_spot()
    {
        Choose(ClusterSource.Monitoring);

        var view = await _service.ClusterAsync(M.Aks, Ct);

        Assert.Equal(0, _cloud.Connects);
        Assert.Empty(view.Snapshot!.BlindSpots);
        Assert.Null(view.Snapshot.Monitoring!.ApiProblem);
    }

    [Fact]
    public async Task A_cluster_your_sign_in_cannot_use_goes_straight_to_monitoring()
    {
        Assert.Empty((await _service.ClusterAsync(M.Aks with { ApiSupported = false }, Ct)).Snapshot!.BlindSpots);
        Assert.Equal(0, _cloud.Connects);
    }

    [Fact]
    public async Task Monitoring_does_not_stand_in_when_it_is_off_not_wanted_or_the_cluster_is_stopped()
    {
        Assert.Equal("test.no-api", (await _service.ClusterAsync(M.Aks with { MonitoringSource = null }, Ct)).Error!.RuleId);
        Assert.Equal("test.no-api", (await _service.ClusterAsync(M.Aks with { Stopped = true, ApiSupported = false }, Ct)).Error!.RuleId);
        Choose(ClusterSource.Api);
        Assert.Equal("test.no-api", (await _service.ClusterAsync(M.Aks, Ct)).Error!.RuleId);
        Assert.Equal(0, _cloud.Reads);

        Choose(ClusterSource.Monitoring);
        Assert.Equal("k8s.no-monitoring", (await _service.ClusterAsync(M.Aks with { MonitoringSource = null }, Ct)).Error!.RuleId);
    }

    [Fact]
    public async Task When_both_fail_both_reasons_are_given()
    {
        _cloud.Data = M.Data([], nodes: []);

        var error = (await _service.ClusterAsync(M.Aks, Ct)).Error!;

        Assert.Equal("test.no-api", error.RuleId);
        Assert.Contains("private network", error.LikelyCause);
        Assert.Contains("nothing recorded", error.LikelyCause);
    }

    [Fact]
    public void An_api_that_refuses_every_list_counts_as_unreadable()
    {
        var refused = Snapshot() with { BlindSpots = [new BlindSpot("test", "pods", "Forbidden")] };

        Assert.True(KubernetesService.SawNothing(refused));
        Assert.False(KubernetesService.SawNothing(refused with { Pods = [Pod("a")] }));
        Assert.True(KubernetesService.SawNothing(Snapshot() with { AllRefused = new Explanation("test.no-access", "Not allowed", "Every namespace refused", []) }));
        Assert.False(KubernetesService.SawNothing(Snapshot())); // an empty cluster, read fine
    }

    [Fact]
    public async Task Logs_are_followed_through_monitoring_in_watched_namespaces()
    {
        _cloud.Lines.Enqueue(new MonitoredLogs(
            [new(Ns, "web-7d9f8c6b5-a", "app", Now, "one"), new("kube-system", "web-proxy", "app", Now, "hidden"), new(Ns, "web-7d9f8c6b5-b", "app", Now, "two")], Now.AddMinutes(1), Truncated: true));
        await using var streamer = new LogStreamer(_service, _clients, _monitoring, _settings, _engine, new Clock());

        await streamer.StartAsync("web", [_prod], onlyNew: false);
        for (var i = 0; i < 200 && (streamer.Buffer.Count < 2 || streamer.Problems.Count == 0); i++)
            await Task.Delay(20, Ct);
        await streamer.StopAsync();

        Assert.Equal(["one", "two"], streamer.Buffer.Tail(10).Select(l => l.Text));
        Assert.Equal([0, 1], streamer.Streams.Select(s => s.Index));
        Assert.Equal("test.no-api", Assert.Single(streamer.Monitored).ApiProblem!.RuleId);
        Assert.Contains("only the newest", Assert.Single(streamer.Problems).Reason);
        Assert.Equal(("web", Now.AddMinutes(-15)), _cloud.Asked.First());
        Assert.All(streamer.Streams, s => Assert.Equal(StreamState.Ended, s.State));
    }

    [Fact]
    public async Task Log_suggestions_come_from_monitoring_too()
    {
        await using var streamer = new LogStreamer(_service, _clients, _monitoring, _settings, _engine, new Clock());

        var targets = await streamer.TargetsAsync([_prod], Ct);

        Assert.Equal("matches 1 running pod", targets.Describe("web"));
        Assert.Contains(targets.Suggestions, s => s.Value == "web");
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeCloud : IKubernetesClusterProvider, IClusterMonitoringProvider
    {
        public int Connects { get; private set; }
        public int Reads { get; private set; }
        public MonitoredCluster Data { get; set; } = M.Data([M.Row("web-7d9f8c6b5-a", state: "waiting", reason: "CrashLoopBackOff")]);
        public ConcurrentQueue<MonitoredLogs> Lines { get; } = new();
        public ConcurrentQueue<(string, DateTimeOffset)> Asked { get; } = new();
        public string Provider => "cloud";

        public Task<ProviderResult<IReadOnlyList<KubernetesCluster>>> ListClustersAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<KubernetesCluster>>([M.Aks], []));

        public Task<KubernetesConnection> ConnectAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
        {
            Connects++;
            throw new ExplainedException(new Explanation("test.no-api", "Not reachable", "It's in a private network.", []));
        }

        public Task<MonitoredCluster> ReadAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Data);
        }

        public Task<IReadOnlyList<MonitoredLogLine>> GetLastLogsAsync(KubernetesCluster cluster, string ns, string pod, int maxLines, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<MonitoredLogs> GetNewLogsAsync(KubernetesCluster cluster, string podNameContains, DateTimeOffset arrivedAfter, CancellationToken cancellationToken)
        {
            Asked.Enqueue((podNameContains, arrivedAfter));
            return Task.FromResult(Lines.TryDequeue(out var logs) ? logs : new MonitoredLogs([], arrivedAfter, false));
        }

        public IReadOnlyList<string> Commands(KubernetesCluster cluster) => [];
    }
}
