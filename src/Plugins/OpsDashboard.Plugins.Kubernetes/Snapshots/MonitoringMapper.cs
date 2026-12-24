using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using k8s.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Plugins.Kubernetes.Analysis;

namespace OpsDashboard.Plugins.Kubernetes.Snapshots;

/// <summary>
/// Turns what a cloud's monitoring recorded about a cluster into the objects the Kubernetes API would have returned, as far as
/// it knows them, so the same rules and pages work on both. What isn't recorded is left out rather than guessed. Pure.
/// </summary>
internal static partial class MonitoringMapper
{
    /// <summary>
    /// Monitoring writes one batch per collection (every minute, or up to every 30 with cost settings), so anything not in the
    /// newest batch is gone. The slack covers batches written in several parts.
    /// </summary>
    public static readonly TimeSpan BatchSlack = TimeSpan.FromMinutes(5);

    /// <summary>Longer than the slowest collection: with nothing newer, collection has stopped and old state mustn't look current.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(45);

    // Deployments name their ReplicaSets <deployment>-<pod template hash>, and cron jobs their jobs <cron job>-<scheduled minute>.
    [GeneratedRegex(@"^(?<name>.+)-[bcdfghjklmnpqrstvwxz2456789]{5,10}$")]
    private static partial Regex OwnedReplicaSet();

    [GeneratedRegex(@"^(?<name>.+)-\d{8,11}$")]
    private static partial Regex OwnedJob();

    [GeneratedRegex("(?:pull|pulling) image \"(?<image>[^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex PulledImage();

    /// <exception cref="ExplainedException">There's no data, or it's too old to say anything about now.</exception>
    public static ClusterSnapshot Map(KubernetesCluster cluster, MonitoredCluster data, Func<string, bool> inScope, DateTimeOffset now)
    {
        var source = cluster.MonitoringSource ?? "monitoring";
        var seen = data.Containers.Select(c => c.SeenAt).Concat(data.Nodes.Select(n => n.SeenAt)).DefaultIfEmpty().Max();
        if (seen == default)
            throw new ExplainedException(NoData(cluster, source, "has nothing recorded for it in the last 2 hours"));
        if (now - seen > StaleAfter)
            throw new ExplainedException(NoData(cluster, source, $"last recorded something at {seen:yyyy-MM-dd HH:mm} UTC, too long ago to say what's happening now"));

        var current = Newest(data.Containers, c => c.SeenAt);
        var events = data.Events.Where(e => e.Kind == "Node" || inScope(e.Namespace)).ToList();
        var eventsByPod = events.Where(e => e.Kind == "Pod").ToLookup(e => (e.Namespace, e.Name));
        var watched = current.Where(c => inScope(c.Namespace)).ToList();
        var pods = watched
            .GroupBy(c => (c.Namespace, c.Pod))
            // A stateful set's replacement pod has the old one's name: keep the newer.
            .Select(g => g.GroupBy(c => c.PodUid).MaxBy(u => u.Max(c => c.PodCreated))!.ToList())
            .Select(g => Pod(g, eventsByPod[(g[0].Namespace, g[0].Pod)].ToList()))
            .ToList();
        var replicaSets = pods.Where(p => OwnerKind(p) == "ReplicaSet").GroupBy(OwnerKey).Select(ReplicaSet).ToList();
        var jobs = pods.Where(p => OwnerKind(p) == "Job").GroupBy(OwnerKey).Select(Job).ToList();

        return new ClusterSnapshot(cluster, now)
        {
            AllNamespaces = current.Select(c => c.Namespace).Concat(data.Deployments.Select(d => d.Namespace)).Where(n => n.Length > 0).Distinct().Order().ToList(),
            Namespaces = watched.Select(c => c.Namespace).Distinct().Order().ToList(),
            Nodes = Newest(data.Nodes, n => n.SeenAt).Select(Node).ToList(),
            Pods = pods,
            ReplicaSets = replicaSets,
            Jobs = jobs,
            Deployments = Deployments(Newest(data.Deployments, d => d.SeenAt).Where(d => inScope(d.Namespace)), replicaSets, pods),
            StatefulSets = pods.Where(p => OwnerKind(p) == "StatefulSet").GroupBy(OwnerKey).Select(g => new V1StatefulSet
            {
                Metadata = Meta(g.Key.Namespace, g.Key.Name),
                Spec = new V1StatefulSetSpec { Replicas = Staying(g).Count, Template = Template(g) },
                Status = new V1StatefulSetStatus { Replicas = Staying(g).Count, ReadyReplicas = Staying(g).Count(Running) },
            }).ToList(),
            DaemonSets = pods.Where(p => OwnerKind(p) == "DaemonSet").GroupBy(OwnerKey).Select(g => new V1DaemonSet
            {
                Metadata = Meta(g.Key.Namespace, g.Key.Name),
                Spec = new V1DaemonSetSpec { Template = Template(g) },
                Status = new V1DaemonSetStatus
                {
                    DesiredNumberScheduled = Staying(g).Count, NumberReady = Staying(g).Count(Running), NumberUnavailable = Staying(g).Count(p => !Running(p)),
                },
            }).ToList(),
            CronJobs = jobs.Where(j => Owners.CronJobOf(j) is not null).GroupBy(j => (j.Metadata.NamespaceProperty, Name: Owners.CronJobOf(j)!)).Select(g => new V1CronJob
            {
                Metadata = Meta(g.Key.NamespaceProperty, g.Key.Name),
                Status = new V1CronJobStatus { LastScheduleTime = g.Max(j => j.Metadata.CreationTimestamp) },
            }).ToList(),
            Autoscalers = Newest(data.Autoscalers, a => a.SeenAt).Where(a => inScope(a.Namespace)).Select(a => new V2HorizontalPodAutoscaler
            {
                Metadata = Meta(a.Namespace, a.Name),
                Spec = new V2HorizontalPodAutoscalerSpec { MinReplicas = a.Min, MaxReplicas = a.Max, ScaleTargetRef = new V2CrossVersionObjectReference { Kind = a.TargetKind, Name = a.TargetName } },
                Status = new V2HorizontalPodAutoscalerStatus { CurrentReplicas = a.Current },
            }).ToList(),
            Events = events.Select(e => Event(cluster, e)).ToList(),
            Monitoring = new MonitoredSource(source, seen),
        };
    }

    private static IReadOnlyList<T> Newest<T>(IReadOnlyList<T> rows, Func<T, DateTimeOffset> seen)
    {
        if (rows.Count == 0)
            return rows;
        var from = rows.Max(seen) - BatchSlack;
        return rows.Where(r => seen(r) >= from).ToList();
    }

    private static Explanation NoData(KubernetesCluster cluster, string source, string what) => new(
        "k8s.monitoring-no-data", $"No recent data in {source}",
        $"{source} is turned on for {cluster.Name}, but {what}. The cluster may be stopped, its monitoring agent may not be running or able to send, or the workspace may have reached its daily cap.",
        [
            "Check the cluster is running, and its monitoring agent's pods in kube-system (ama-logs on AKS).",
            "Check the Log Analytics workspace's daily cap, and that the data collection settings include Kubernetes objects.",
        ],
        Commands.Kubectl(cluster, "-n kube-system get pods -l component=ama-logs-agent"));

    private static V1Pod Pod(IReadOnlyList<MonitoredContainer> rows, IReadOnlyList<MonitoredEvent> events)
    {
        var first = rows[0];
        var terminating = first.PodStatus == "Terminating";
        var finished = first.PodStatus is "Succeeded" or "Failed";
        MonitoredEvent? Latest(params string[] reasons) => events.Where(e => reasons.Contains(e.Reason)).MaxBy(e => e.LastSeen);

        var containers = rows.Where(r => r.Container.Length > 0).OrderBy(r => r.Container, StringComparer.Ordinal)
            // Init containers are recorded without saying so. One that completed in a pod that's still going is one.
            .Select(r => (Row: r, Init: !finished && r is { State: "terminated", Reason: "Completed" }, Image: ImageOf(r, events)))
            .ToList();
        var failure = Latest("Failed", "InspectFailed", "FailedMount", "FailedAttachVolume")?.Message;
        var conditions = new List<V1PodCondition>();
        if (first.Node.Length > 0)
            conditions.Add(new V1PodCondition { Type = "PodScheduled", Status = "True" });
        else if (first.PodStatus == "Pending")
            conditions.Add(new V1PodCondition { Type = "PodScheduled", Status = "False", Message = Latest("FailedScheduling")?.Message ?? "no reason was recorded" });

        var evicted = first.PodStatus == "Failed" ? Latest("Evicted") : null;
        var meta = Meta(first.Namespace, first.Pod, first.PodCreated);
        meta.Uid = first.PodUid;
        if (terminating)
            meta.DeletionTimestamp = first.SeenAt.UtcDateTime;
        if (first.ControllerKind.Length > 0)
            meta.OwnerReferences = [Owner(first.ControllerKind, first.ControllerName)];

        return new V1Pod
        {
            Metadata = meta,
            Spec = new V1PodSpec
            {
                NodeName = first.Node.Length > 0 ? first.Node : null,
                Containers = [.. containers.Where(c => !c.Init).Select(c => new V1Container { Name = c.Row.Container, Image = c.Image })],
                InitContainers = [.. containers.Where(c => c.Init).Select(c => new V1Container { Name = c.Row.Container, Image = c.Image })],
            },
            Status = new V1PodStatus
            {
                Phase = terminating ? "Running" : first.PodStatus,
                Reason = evicted is null ? null : "Evicted",
                Message = evicted?.Message,
                Conditions = conditions,
                ContainerStatuses = [.. containers.Where(c => !c.Init).Select(c => Status(c.Row, c.Image, failure))],
                InitContainerStatuses = [.. containers.Where(c => c.Init).Select(c => Status(c.Row, c.Image, failure))],
            },
        };
    }

    private static V1ContainerStatus Status(MonitoredContainer c, string image, string? failure) => new()
    {
        Name = c.Container,
        Image = image,
        ImageID = "",
        RestartCount = c.Restarts,
        // Readiness isn't recorded: running is the closest there is, and the page says so.
        Ready = c.State == "running",
        State = c.State switch
        {
            "running" => new V1ContainerState { Running = new V1ContainerStateRunning { StartedAt = c.Started?.UtcDateTime } },
            "waiting" => new V1ContainerState { Waiting = new V1ContainerStateWaiting { Reason = c.Reason, Message = c.Reason is "CrashLoopBackOff" or "ContainerCreating" or "PodInitializing" ? null : failure } },
            "terminated" => new V1ContainerState { Terminated = Terminated(c.Reason, null) },
            _ => null,
        },
        LastState = c.LastReason.Length == 0 ? null : new V1ContainerState { Terminated = Terminated(c.LastReason, c.LastFinished) },
    };

    /// <summary>Exit codes aren't recorded, only Kubernetes' reason. Two reasons imply one.</summary>
    private static V1ContainerStateTerminated Terminated(string reason, DateTimeOffset? finished) => new()
    {
        Reason = reason,
        ExitCode = reason switch { "Completed" => 0, "OOMKilled" => 137, _ => ExitCodes.NotRecorded },
        FinishedAt = finished?.UtcDateTime,
    };

    /// <summary>A container whose image never arrived has no recorded image, but the event about it names it.</summary>
    private static string ImageOf(MonitoredContainer c, IReadOnlyList<MonitoredEvent> events) =>
        c.Image.Length > 0 || c.State != "waiting" ? c.Image
        : events.OrderByDescending(e => e.LastSeen).Select(e => PulledImage().Match(e.Message)).FirstOrDefault(m => m.Success)?.Groups["image"].Value ?? "";

    private static IReadOnlyList<V1Deployment> Deployments(IEnumerable<MonitoredDeployment> recorded, IReadOnlyList<V1ReplicaSet> replicaSets, IReadOnlyList<V1Pod> pods)
    {
        var podsOf = pods.Where(p => OwnerKind(p) == "ReplicaSet")
            .ToLookup(p => (p.Metadata.NamespaceProperty, Name: DeploymentOf(p.Metadata.OwnerReferences[0].Name)));
        var result = new Dictionary<(string, string), V1Deployment>();
        foreach (var d in recorded)
        {
            // What Kubernetes itself calls available, with the default rolling update settings (at most a quarter missing, rounded down).
            var available = d.Available >= d.Desired - d.Desired / 4;
            result[(d.Namespace, d.Name)] = new V1Deployment
            {
                Metadata = Meta(d.Namespace, d.Name, d.Created),
                Spec = new V1DeploymentSpec { Replicas = d.Desired, Selector = new V1LabelSelector(), Template = Template(podsOf[(d.Namespace, d.Name)]) },
                Status = new V1DeploymentStatus
                {
                    Replicas = Math.Max(d.Desired, podsOf[(d.Namespace, d.Name)].Count()), ReadyReplicas = d.Ready, UpdatedReplicas = d.Updated, AvailableReplicas = d.Available,
                    Conditions = [new V1DeploymentCondition { Type = "Available", Status = available ? "True" : "False" }],
                },
            };
        }
        // Without replica counts: a deployment is whatever its replica sets' pods show. What it wants isn't known, so nothing is judged from it.
        foreach (var owner in replicaSets.Select(r => (r.Metadata.NamespaceProperty, Owners.Controller(r.Metadata)?.Name)).Where(o => o.Name is not null).Distinct())
        {
            var staying = Staying(podsOf[(owner.NamespaceProperty, owner.Name)]);
            result.TryAdd((owner.NamespaceProperty, owner.Name!), new V1Deployment
            {
                Metadata = Meta(owner.NamespaceProperty, owner.Name!),
                Spec = new V1DeploymentSpec { Replicas = staying.Count, Selector = new V1LabelSelector(), Template = Template(staying) },
                Status = new V1DeploymentStatus { ReadyReplicas = staying.Count(Running) },
            });
        }
        return [.. result.Values];
    }

    private static string? DeploymentOf(string replicaSet) => OwnedReplicaSet().Match(replicaSet) is { Success: true } m ? m.Groups["name"].Value : null;

    private static V1ReplicaSet ReplicaSet(IGrouping<(string Namespace, string Name), V1Pod> pods)
    {
        var meta = Meta(pods.Key.Namespace, pods.Key.Name);
        meta.CreationTimestamp = pods.Min(p => p.Metadata.CreationTimestamp);
        if (DeploymentOf(pods.Key.Name) is { } deployment)
            meta.OwnerReferences = [Owner("Deployment", deployment)];
        return new V1ReplicaSet { Metadata = meta };
    }

    private static V1Job Job(IGrouping<(string Namespace, string Name), V1Pod> pods)
    {
        var meta = Meta(pods.Key.Namespace, pods.Key.Name);
        meta.CreationTimestamp = pods.Min(p => p.Metadata.CreationTimestamp);
        if (OwnedJob().Match(pods.Key.Name) is { Success: true } m)
            meta.OwnerReferences = [Owner("CronJob", m.Groups["name"].Value)];
        var failed = pods.All(p => p.Status.Phase == "Failed");
        return new V1Job
        {
            Metadata = meta,
            Status = new V1JobStatus
            {
                Conditions = failed ? [new V1JobCondition { Type = "Failed", Status = "True", Reason = "PodFailed", Message = "Every pod it has left failed. Kubernetes may still retry it." }] : null,
            },
        };
    }

    private static V1Node Node(MonitoredNode n) => new()
    {
        Metadata = new V1ObjectMeta { Name = n.Name },
        Status = new V1NodeStatus
        {
            Conditions =
            [
                .. n.Conditions.Select(c => new V1NodeCondition { Type = c, Status = "True" }),
                .. n.Conditions.Contains("Ready") ? Array.Empty<V1NodeCondition>() : [new V1NodeCondition { Type = "Ready", Status = "False", Reason = "NotReady", Message = "No reason was recorded." }],
            ],
            NodeInfo = new V1NodeSystemInfo { KubeletVersion = n.Version },
        },
    };

    /// <summary>The event's own id isn't recorded, so it gets one from what identifies it: the same each time it's read.</summary>
    private static Corev1Event Event(KubernetesCluster cluster, MonitoredEvent e) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Uid = "monitored-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', cluster.Id, e.Namespace, e.Kind, e.Name, e.Reason, e.Message, e.FirstSeen?.ToUnixTimeSeconds())))[..16]),
            NamespaceProperty = e.Namespace,
        },
        InvolvedObject = new V1ObjectReference { Kind = e.Kind, Name = e.Name, NamespaceProperty = e.Namespace },
        Type = e.Type,
        Reason = e.Reason,
        Message = e.Message,
        Count = e.Count,
        FirstTimestamp = e.FirstSeen?.UtcDateTime,
        LastTimestamp = e.LastSeen.UtcDateTime,
    };

    private static V1PodTemplateSpec? Template(IEnumerable<V1Pod> pods) =>
        pods.MaxBy(p => p.Metadata.CreationTimestamp) is { } newest ? new V1PodTemplateSpec { Spec = new V1PodSpec { Containers = newest.Spec.Containers } } : null;

    private static List<V1Pod> Staying(IEnumerable<V1Pod> pods) => pods.Where(p => p.Metadata.DeletionTimestamp is null && p.Status.Phase is not ("Failed" or "Succeeded")).ToList();

    private static bool Running(V1Pod pod) => pod.Status.ContainerStatuses.Count > 0 && pod.Status.ContainerStatuses.All(c => c.Ready);

    private static string? OwnerKind(V1Pod pod) => Owners.Controller(pod.Metadata)?.Kind;

    private static (string Namespace, string Name) OwnerKey(V1Pod pod) => (pod.Metadata.NamespaceProperty, Owners.Controller(pod.Metadata)!.Name);

    private static V1OwnerReference Owner(string kind, string name) => new() { ApiVersion = "", Kind = kind, Name = name, Uid = "", Controller = true };

    private static V1ObjectMeta Meta(string ns, string name, DateTimeOffset? created = null) => new() { NamespaceProperty = ns, Name = name, CreationTimestamp = created?.UtcDateTime };
}
