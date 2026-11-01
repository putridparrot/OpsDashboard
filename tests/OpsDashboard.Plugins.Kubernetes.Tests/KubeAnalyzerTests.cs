using k8s.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Plugins.Kubernetes.Analysis;
using static OpsDashboard.Plugins.Kubernetes.Tests.K;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

public sealed class KubeAnalyzerTests
{
    private static IReadOnlyList<KubeProblem> Analyze(Snapshots.ClusterSnapshot s) => KubeAnalyzer.Analyze(s, Now);

    private static KubeProblem Only(Snapshots.ClusterSnapshot s, string rulePrefix) =>
        Assert.Single(Analyze(s), p => p.Key.StartsWith(rulePrefix + "|", StringComparison.Ordinal));

    [Fact]
    public void Healthy_cluster_has_no_problems() =>
        Assert.Empty(Analyze(Snapshot(pods: [Pod("web-1")], replicaSets: [ReplicaSet("web-rs", "web")], deployments: [Deployment("web")])));

    [Fact]
    public void Crash_loop_explains_the_exit_code_and_points_at_previous_logs()
    {
        var pod = Pod("web-1", statuses: Waiting("CrashLoopBackOff", last: Terminated(127)));
        var p = Only(Snapshot(pods: [pod], replicaSets: [ReplicaSet("web-rs", "web")]), "k8s.crash-loop");

        Assert.Equal(Severity.Error, p.Severity);
        Assert.Contains("command wasn't found", p.Detail);
        Assert.Contains("entrypoint", p.Why.LikelyCause);
        Assert.Equal("kubectl --context test -n shop logs web-1 -c app --previous --tail=50", p.Why.Command);
        Assert.Equal(new WorkloadRef("Deployment", Ns, "web"), p.Workload);
    }

    [Fact]
    public void Crash_loop_from_oom_names_the_memory_limit()
    {
        var pod = Pod("web-1", statuses: Waiting("CrashLoopBackOff", last: Terminated(137, "OOMKilled")));

        Assert.Contains("256Mi", Only(Snapshot(pods: [pod]), "k8s.crash-loop").Why.LikelyCause);
    }

    [Fact]
    public void Recent_oom_kill_without_crash_loop_is_a_warning_but_old_ones_are_not()
    {
        var recent = Pod("web-1", statuses: new V1ContainerStatus { Image = "x", ImageID = "", Name = "app", Ready = true, RestartCount = 1,
            State = new V1ContainerState { Running = new V1ContainerStateRunning() },
            LastState = new V1ContainerState { Terminated = Terminated(137, "OOMKilled", Now.AddMinutes(-10)) },
        });
        Assert.Equal(Severity.Warning, Only(Snapshot(pods: [recent]), "k8s.oom-killed").Severity);

        recent.Status.ContainerStatuses[0].LastState.Terminated.FinishedAt = Now.AddHours(-3).UtcDateTime;
        Assert.Empty(Analyze(Snapshot(pods: [recent])));
    }

    [Theory]
    [InlineData("manifest unknown", "doesn't exist")]
    [InlineData("pull access denied, unauthorized: authentication required", "refused the pull")]
    [InlineData("toomanyrequests: rate limit", "rate-limiting")]
    [InlineData("dial tcp: i/o timeout", "couldn't reach the registry")]
    public void Image_pull_failures_get_a_cause_from_the_message(string message, string expected)
    {
        var pod = Pod("web-1", statuses: Waiting("ImagePullBackOff", message));

        Assert.Contains(expected, Only(Snapshot(pods: [pod]), "k8s.image-pull").Why.LikelyCause);
    }

    [Fact]
    public void Missing_secret_is_a_container_config_error() =>
        Assert.Contains("secret or config map",
            Only(Snapshot(pods: [Pod("web-1", statuses: Waiting("CreateContainerConfigError", "secret \"db\" not found"))]), "k8s.container-config").Why.LikelyCause);

    [Theory]
    [InlineData("0/3 nodes are available: 3 Insufficient cpu.", "free CPU or memory")]
    [InlineData("0/3 nodes are available: 3 node(s) didn't match Pod's node affinity/selector.", "node selector")]
    [InlineData("0/3 nodes are available: 3 node(s) had untolerated taint {dedicated: gpu}.", "taints")]
    [InlineData("0/3 nodes are available: pod has unbound immediate PersistentVolumeClaims.", "PersistentVolumeClaim")]
    public void Unschedulable_pods_get_the_schedulers_reason_explained(string message, string expected)
    {
        var pod = Pending(Now.AddMinutes(-10), message);

        var p = Only(Snapshot(pods: [pod]), "k8s.unschedulable");
        Assert.Contains(expected, p.Why.LikelyCause);
        Assert.Contains(message, p.Detail);
    }

    [Fact]
    public void Briefly_pending_pods_are_not_reported_yet() =>
        Assert.Empty(Analyze(Snapshot(pods: [Pending(Now.AddSeconds(-30), "0/3 nodes are available: 3 Insufficient cpu.")])));

    [Fact]
    public void Pods_stuck_creating_are_reported_after_a_while()
    {
        var pod = Pod("web-1", phase: "Pending", statuses: Waiting("ContainerCreating", restarts: 0));
        pod.Metadata.CreationTimestamp = Now.AddMinutes(-15).UtcDateTime;
        pod.Status.Conditions = [new V1PodCondition { Status = "True", Type = "PodScheduled" }];

        Assert.Equal(Severity.Warning, Only(Snapshot(pods: [pod]), "k8s.stuck-creating").Severity);
    }

    [Fact]
    public void Not_ready_node_is_critical_and_pressure_is_a_warning()
    {
        var node = new V1Node
        {
            Metadata = new V1ObjectMeta { Name = "node-1" },
            Status = new V1NodeStatus { Conditions = [new V1NodeCondition { Status = "Unknown", Type = "Ready", Reason = "NodeStatusUnknown" }, new V1NodeCondition { Status = "True", Type = "MemoryPressure" }] },
        };
        var problems = Analyze(Snapshot(nodes: [node]));

        Assert.Equal(Severity.Critical, Assert.Single(problems, p => p.Key.StartsWith("k8s.node-not-ready")).Severity);
        Assert.Contains("memory", Assert.Single(problems, p => p.Key.StartsWith("k8s.node-pressure")).Title);
    }

    [Fact]
    public void Evicted_pods_are_grouped_by_workload()
    {
        var evicted = Enumerable.Range(1, 3).Select(i =>
        {
            var pod = Pod($"web-{i}", phase: "Failed");
            pod.Status.Reason = "Evicted";
            pod.Status.Message = "The node was low on resource: memory.";
            return pod;
        });

        var p = Only(Snapshot(pods: evicted, replicaSets: [ReplicaSet("web-rs", "web")]), "k8s.evicted");
        Assert.StartsWith("3 pod(s) of web", p.Title);
        Assert.Contains("memory", p.Detail);
    }

    [Fact]
    public void Repeated_probe_failures_are_reported_and_name_the_probe()
    {
        var events = new[] { Event("Unhealthy", "Pod", "web-1", "Liveness probe failed: HTTP probe failed with statuscode: 500", count: 5) };

        Assert.Equal("k8s.probe-failing", Only(Snapshot(pods: [Pod("web-1")], events: events), "k8s.probe-liveness").Why.RuleId);
    }

    [Fact]
    public void A_single_probe_failure_or_an_old_one_is_ignored()
    {
        Assert.Empty(Analyze(Snapshot(events: [Event("Unhealthy", "Pod", "web-1", "Readiness probe failed", count: 1)])));
        Assert.Empty(Analyze(Snapshot(events: [Event("Unhealthy", "Pod", "web-1", "Readiness probe failed", count: 9, at: Now.AddHours(-2))])));
    }

    [Fact]
    public void Failed_mounts_are_reported() =>
        Only(Snapshot(events: [Event("FailedMount", "Pod", "web-1", "MountVolume.SetUp failed: secret \"tls\" not found")]), "k8s.failed-mount");

    [Fact]
    public void Stuck_rollout_is_an_error()
    {
        var d = Deployment("web", status: s => s.Conditions = [new V1DeploymentCondition { Status = "False", Type = "Progressing", Reason = "ProgressDeadlineExceeded" }]);

        Assert.Equal("kubectl --context test -n shop rollout status deployment/web", Only(Snapshot(deployments: [d]), "k8s.rollout-stuck").Why.Command);
    }

    [Fact]
    public void Autoscaler_at_its_maximum_is_a_warning()
    {
        var hpa = new V2HorizontalPodAutoscaler
        {
            Metadata = Meta("web"),
            Spec = new V2HorizontalPodAutoscalerSpec { MaxReplicas = 10, ScaleTargetRef = new V2CrossVersionObjectReference { Kind = "Deployment", Name = "web" }, MinReplicas = 2 },
            Status = new V2HorizontalPodAutoscalerStatus { CurrentReplicas = 10, DesiredReplicas = 10 },
        };

        Assert.Equal(new WorkloadRef("Deployment", Ns, "web"), Only(Snapshot(autoscalers: [hpa]), "k8s.hpa-at-max").Workload);
    }

    [Fact]
    public void Mixed_images_are_reported_only_when_no_rollout_is_running()
    {
        var old = Pod("web-1");
        var updated = Pod("web-2");
        updated.Spec.Containers[0].Image = "shop/web:2.0";
        var rs = ReplicaSet("web-rs", "web");

        Only(Snapshot(pods: [old, updated], replicaSets: [rs], deployments: [Deployment("web")]), "k8s.mixed-images");

        var rolling = Deployment("web", status: s => s.UpdatedReplicas = 1);
        Assert.DoesNotContain(Analyze(Snapshot(pods: [old, updated], replicaSets: [rs], deployments: [rolling])), p => p.Key.StartsWith("k8s.mixed-images"));
    }

    [Fact]
    public void Failed_cron_job_run_is_reported()
    {
        var cron = Cron("*/5 * * * *", lastScheduled: Now.AddMinutes(-3));
        var job = new V1Job
        {
            Metadata = Meta("report-123", "report", "CronJob"),
            Status = new V1JobStatus { Conditions = [new V1JobCondition { Status = "True", Type = "Failed", Reason = "BackoffLimitExceeded" }] },
        };

        Assert.Contains("every retry", Only(Snapshot(cronJobs: [cron], jobs: [job]), "k8s.cronjob-failed").Why.LikelyCause);
    }

    [Fact]
    public void Overdue_cron_job_is_reported_but_suspended_or_on_time_ones_are_not()
    {
        Only(Snapshot(cronJobs: [Cron("0 * * * *", lastScheduled: Now.AddHours(-3))]), "k8s.cronjob-overdue");
        Assert.Empty(Analyze(Snapshot(cronJobs: [Cron("0 * * * *", lastScheduled: Now.AddMinutes(-30))])));
        Assert.Empty(Analyze(Snapshot(cronJobs: [Cron("0 * * * *", lastScheduled: Now.AddHours(-3), suspended: true)])));
    }

    [Fact]
    public void Cron_schedules_with_a_time_zone_prefix_are_understood()
    {
        var next = KubeAnalyzer.NextExpectedRun(Cron("CRON_TZ=UTC 30 1 * * *", lastScheduled: new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)));

        Assert.Equal(new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void Unreadable_schedules_are_skipped_rather_than_failing() =>
        Assert.Null(KubeAnalyzer.NextExpectedRun(Cron("not a schedule", lastScheduled: Now)));

    [Theory]
    [InlineData(0, null, "normally")]
    [InlineData(1, null, "error")]
    [InlineData(127, null, "wasn't found")]
    [InlineData(137, null, "SIGKILL")]
    [InlineData(137, "OOMKilled", "memory")]
    [InlineData(143, null, "SIGTERM")]
    [InlineData(139, null, "segmentation fault")]
    [InlineData(130, null, "signal 2")]
    public void Exit_codes_are_explained(int code, string? reason, string expected) =>
        Assert.Contains(expected, ExitCodes.Meaning(code, reason));

    private static V1Pod Pending(DateTimeOffset created, string message)
    {
        var pod = Pod("big-1", phase: "Pending");
        pod.Metadata.CreationTimestamp = created.UtcDateTime;
        pod.Status.ContainerStatuses = null;
        pod.Status.Conditions = [new V1PodCondition { Status = "False", Type = "PodScheduled", Reason = "Unschedulable", Message = message }];
        return pod;
    }

    private static V1CronJob Cron(string schedule, DateTimeOffset lastScheduled, bool suspended = false) => new()
    {
        Metadata = Meta("report", created: Now.AddDays(-30)),
        Spec = new V1CronJobSpec { JobTemplate = new V1JobTemplateSpec(), Schedule = schedule, Suspend = suspended },
        Status = new V1CronJobStatus { LastScheduleTime = lastScheduled.UtcDateTime },
    };
}
