using Cronos;
using k8s.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Pages;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes.Analysis;

/// <summary>A problem found in a cluster snapshot. <see cref="Key"/> is stable while the problem lasts.</summary>
public sealed record KubeProblem(string Key, Severity Severity, string Title, string Detail, Explanation Why)
{
    public string? Namespace { get; init; }
    public string ObjectKind { get; init; } = "";
    public string ObjectName { get; init; } = "";
    public WorkloadRef? Workload { get; init; }
}

/// <summary>"What's wrong now" in a cluster. Pure: everything comes from the snapshot and the time.</summary>
public static class KubeAnalyzer
{
    public static readonly TimeSpan PendingGrace = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CreatingGrace = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RecentEvents = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan RecentOomKill = TimeSpan.FromHours(1);
    public const int ProbeFailureThreshold = 3;

    public static IReadOnlyList<KubeProblem> Analyze(ClusterSnapshot s, DateTimeOffset now)
    {
        var owners = new Owners(s);
        var problems = new List<KubeProblem>();
        problems.AddRange(Nodes(s));
        foreach (var pod in s.Pods)
            problems.AddRange(Pod(s, pod, owners, now));
        problems.AddRange(Evictions(s, owners));
        problems.AddRange(FromEvents(s, owners, now));
        problems.AddRange(Deployments(s));
        problems.AddRange(StatefulSets(s));
        problems.AddRange(DaemonSets(s));
        problems.AddRange(Autoscalers(s));
        problems.AddRange(MixedImages(s, owners));
        problems.AddRange(CronJobs(s, now));

        return problems.DistinctBy(p => p.Key)
            .OrderByDescending(p => p.Severity).ThenBy(p => p.Namespace).ThenBy(p => p.Title)
            .ToList();
    }

    // ---- Pods -------------------------------------------------------------------------------------------------

    private static IEnumerable<KubeProblem> Pod(ClusterSnapshot s, V1Pod pod, Owners owners, DateTimeOffset now)
    {
        if (pod.Status?.Reason == "Evicted")
            yield break;

        var ns = pod.Metadata.NamespaceProperty;
        var name = pod.Metadata.Name;
        var workload = owners.WorkloadOf(pod);
        var describe = s.Kubectl($"-n {ns} describe pod {name}");

        KubeProblem Problem(string rule, string suffix, Severity severity, string title, string detail, Explanation why) =>
            new($"{rule}|{ns}/{name}{suffix}", severity, title, detail, why) { Namespace = ns, ObjectKind = "Pod", ObjectName = name, Workload = workload };

        var statuses = (pod.Status?.InitContainerStatuses ?? []).Concat(pod.Status?.ContainerStatuses ?? []);
        foreach (var c in statuses)
        {
            var waiting = c.State?.Waiting;
            var last = c.LastState?.Terminated;
            switch (waiting?.Reason)
            {
                case "CrashLoopBackOff":
                    yield return Problem("k8s.crash-loop", $"/{c.Name}", Severity.Error,
                        $"{name} is crash looping",
                        $"Container {c.Name} keeps stopping and being restarted ({c.RestartCount} restarts). Last stop: {(last is null ? "no details yet" : ExitCodes.Describe(last))}.",
                        new Explanation("k8s.crash-loop", "Crash loop", CrashCause(last, MemoryLimit(s, pod, c.Name)),
                            ["Read the previous run's logs: the last lines usually say why it stopped.", "Check recent changes to its config, secrets or image."],
                            s.Kubectl($"-n {ns} logs {name} -c {c.Name} --previous --tail=50")));
                    break;

                case "ErrImagePull" or "ImagePullBackOff":
                    yield return Problem("k8s.image-pull", $"/{c.Name}", Severity.Error,
                        $"{name} can't pull its image",
                        $"Container {c.Name} can't pull {c.Image}. {waiting.Message}".Trim(),
                        new Explanation("k8s.image-pull", "Image pull failing", ImagePullCause(c.Image, waiting.Message ?? ""),
                            ["Check the image name and tag exist in the registry.", "Check the cluster is allowed to pull from that registry."],
                            describe));
                    break;

                case "InvalidImageName":
                    yield return Problem("k8s.image-name", $"/{c.Name}", Severity.Error,
                        $"{name} has an invalid image name", $"Container {c.Name}: \"{c.Image}\" isn't a valid image reference.",
                        new Explanation("k8s.image-name", "Invalid image name", "The image reference in the spec is malformed (often an empty tag from an unset variable).",
                            ["Check the image field in the workload's spec or Helm values."], describe));
                    break;

                case "CreateContainerConfigError" or "CreateContainerError":
                    yield return Problem("k8s.container-config", $"/{c.Name}", Severity.Error,
                        $"{name} can't create its container", $"Container {c.Name}: {waiting.Message}",
                        new Explanation("k8s.container-config", "Container config error",
                            waiting.Message is { } m && (m.Contains("secret", StringComparison.OrdinalIgnoreCase) || m.Contains("configmap", StringComparison.OrdinalIgnoreCase))
                                ? $"A secret or config map (or a key in one) that the container uses doesn't exist: {m}"
                                : $"Kubernetes couldn't create the container from its spec: {waiting.Message}",
                            ["Check the secrets and config maps the pod references exist in its namespace, with the expected keys."], describe));
                    break;
            }

            if (waiting?.Reason != "CrashLoopBackOff" && last?.Reason == "OOMKilled"
                && KubeTime.Of(last.FinishedAt) is { } killedAt && now - killedAt < RecentOomKill)
            {
                yield return Problem("k8s.oom-killed", $"/{c.Name}", Severity.Warning,
                    $"{name} was OOMKilled",
                    $"Container {c.Name} was killed {TimeText.Ago(killedAt, now)} for exceeding its memory limit ({MemoryLimit(s, pod, c.Name) ?? "none set"}). Restarts so far: {c.RestartCount}.",
                    new Explanation("k8s.oom-killed", "Out of memory",
                        "It used more memory than its limit, so the kernel killed it. Either the limit is too low for its normal load, or memory grows until it's killed (a leak).",
                        ["Compare its memory use with the limit over time.", "Raise the limit, or find what makes memory grow."],
                        describe));
            }
        }

        if (pod.Status?.Phase != "Pending" || KubeTime.Of(pod.Metadata.CreationTimestamp) is not { } created)
            yield break;

        var age = now - created;
        var scheduled = pod.Status.Conditions?.FirstOrDefault(c => c.Type == "PodScheduled");
        if (scheduled?.Status == "False" && age > PendingGrace)
        {
            var message = scheduled.Message ?? scheduled.Reason ?? "";
            yield return Problem("k8s.unschedulable", "", Severity.Error,
                $"{name} can't be scheduled",
                $"Pending for {TimeText.Ago(age).Replace(" ago", "")}. The scheduler says: {message}",
                new Explanation("k8s.unschedulable", "Can't be scheduled", SchedulingCause(message),
                    ["Read the scheduler's message in the pod's events.", "Compare the pod's requests and selectors with the nodes available."],
                    describe));
        }
        else if (scheduled?.Status == "True" && age > CreatingGrace
                 && statuses.Any(c => c.State?.Waiting?.Reason is "ContainerCreating" or "PodInitializing"))
        {
            yield return Problem("k8s.stuck-creating", "", Severity.Warning,
                $"{name} is stuck starting",
                $"Scheduled on {pod.Spec?.NodeName} {TimeText.Ago(created, now)}, but its containers still haven't started.",
                new Explanation("k8s.stuck-creating", "Stuck starting",
                    "Usually a volume that can't be mounted or attached, or a very slow image pull. The pod's events say which.",
                    ["Look for FailedMount / FailedAttachVolume events on the pod."], describe));
        }
    }

    internal static string CrashCause(V1ContainerStateTerminated? last, string? memoryLimit) => last switch
    {
        null => "The container keeps exiting soon after it starts. Its logs from the previous run usually say why.",
        { Reason: "OOMKilled" } => $"It's using more memory than its limit ({memoryLimit ?? "none set"}). Raise the limit, or find why memory grows.",
        { ExitCode: 126 or 127 } => "The container's command can't run: check the image's entrypoint and the command/args in the spec.",
        { ExitCode: 137 } => "It was killed: most often because it didn't stop in time when restarted, e.g. after its liveness probe kept failing.",
        { ExitCode: 0 } => "The process exits successfully but the pod expects it to keep running (a one-shot command in a Deployment?).",
        _ => $"The application exits soon after starting ({ExitCodes.Meaning(last.ExitCode, last.Reason)}). Most often: a missing setting or secret, a dependency it can't reach, or an exception at startup.",
    };

    internal static string ImagePullCause(string image, string message) => message switch
    {
        _ when ContainsAny(message, "not found", "manifest unknown", "NotFound") =>
            $"The image {image} doesn't exist: the tag or repository name is probably wrong, or it was never pushed.",
        _ when ContainsAny(message, "unauthorized", "authentication required", "401", "403", "denied") =>
            "The registry refused the pull. For ACR on AKS, attach the registry to the cluster (AcrPull for the kubelet identity); otherwise add an imagePullSecret.",
        _ when ContainsAny(message, "toomanyrequests", "rate limit") =>
            "The registry is rate-limiting pulls (common with Docker Hub). Use a mirror or authenticated pulls.",
        _ when ContainsAny(message, "i/o timeout", "dial tcp", "no such host", "TLS handshake") =>
            "The node couldn't reach the registry: check DNS, firewall and egress rules from the cluster.",
        _ => $"Pulling {image} failed. {message}".Trim(),
    };

    internal static string SchedulingCause(string message) => message switch
    {
        _ when ContainsAny(message, "Insufficient cpu", "Insufficient memory", "Insufficient ") =>
            "No node has enough free CPU or memory for the pod's requests. Lower the requests, or add nodes (check the cluster autoscaler's limits).",
        _ when ContainsAny(message, "volume node affinity conflict") =>
            "Its volume is in a different zone from the nodes that could run it.",
        _ when ContainsAny(message, "node affinity", "node selector", "nodeSelector") =>
            "No node matches the pod's node selector or affinity rules.",
        _ when ContainsAny(message, "untolerated taint", "taint") =>
            "The nodes have taints the pod doesn't tolerate (e.g. a dedicated node pool, or nodes not ready).",
        _ when ContainsAny(message, "unbound", "PersistentVolumeClaim") =>
            "A PersistentVolumeClaim it uses isn't bound: check the claim's storage class and events.",
        _ when ContainsAny(message, "Too many pods") =>
            "The nodes have reached their maximum number of pods.",
        _ => $"The scheduler couldn't place it: {message}",
    };

    private static string? MemoryLimit(ClusterSnapshot s, V1Pod pod, string container) =>
        s.Monitoring is { } m ? $"not recorded by {m.Name}" :
        pod.Spec?.Containers?.Concat(pod.Spec.InitContainers ?? []).FirstOrDefault(c => c.Name == container)
            ?.Resources?.Limits?.TryGetValue("memory", out var limit) == true ? limit.ToString() : null;

    private static IEnumerable<KubeProblem> Evictions(ClusterSnapshot s, Owners owners) =>
        s.Pods.Where(p => p.Status?.Reason == "Evicted")
            .GroupBy(owners.WorkloadOf)
            .Select(g =>
            {
                var latest = g.MaxBy(p => p.Status?.StartTime ?? p.Metadata.CreationTimestamp)!;
                return new KubeProblem($"k8s.evicted|{g.Key.Namespace}/{g.Key.Kind}/{g.Key.Name}", Severity.Warning,
                    $"{g.Count()} pod(s) of {g.Key.Name} were evicted",
                    latest.Status?.Message ?? "Evicted by the kubelet.",
                    new Explanation("k8s.evicted", "Pods evicted",
                        "The kubelet evicted them because their node ran short of memory or disk, or the pods used more ephemeral storage than allowed. Evicted pods stay listed until deleted.",
                        ["Check the node's memory and disk pressure at the time.", "Set requests that match real usage so pods land on nodes with room."],
                        s.Kubectl($"-n {g.Key.Namespace} get pods --field-selector=status.phase==Failed")))
                {
                    Namespace = g.Key.Namespace, ObjectKind = g.Key.Kind, ObjectName = g.Key.Name, Workload = g.Key,
                };
            });

    // ---- Nodes ------------------------------------------------------------------------------------------------

    private static IEnumerable<KubeProblem> Nodes(ClusterSnapshot s)
    {
        foreach (var node in s.Nodes)
        {
            var name = node.Metadata.Name;
            var describe = s.Kubectl($"describe node {name}");
            var conditions = node.Status?.Conditions ?? [];

            var ready = conditions.FirstOrDefault(c => c.Type == "Ready");
            if (ready?.Status != "True")
            {
                yield return new KubeProblem($"k8s.node-not-ready|{name}", Severity.Critical, $"Node {name} is not ready",
                    $"{ready?.Reason}: {ready?.Message}".Trim(' ', ':'),
                    new Explanation("k8s.node-not-ready", "Node not ready",
                        "The node's kubelet stopped reporting healthy: the VM may be down or overloaded, or it lost its network connection to the control plane. Pods on it won't be updated and may be rescheduled.",
                        ["Check the node's conditions and recent events.", "Check the VM in the cloud console."], describe))
                { ObjectKind = "Node", ObjectName = name };
            }

            foreach (var pressure in conditions.Where(c => c.Type is "MemoryPressure" or "DiskPressure" or "PIDPressure" && c.Status == "True"))
            {
                var kind = pressure.Type.Replace("Pressure", "").ToLowerInvariant();
                yield return new KubeProblem($"k8s.node-pressure|{name}/{pressure.Type}", Severity.Warning, $"Node {name} is low on {kind}",
                    pressure.Message ?? "",
                    new Explanation("k8s.node-pressure", "Node under pressure",
                        $"The node is short of {kind}, so the kubelet may evict pods and won't accept new ones that need it.",
                        ["See which pods use the most on that node.", "Check requests and limits match real usage."], describe))
                { ObjectKind = "Node", ObjectName = name };
            }

            if (node.Spec?.Unschedulable == true)
            {
                yield return new KubeProblem($"k8s.node-cordoned|{name}", Severity.Info, $"Node {name} is cordoned",
                    "No new pods will be scheduled on it.",
                    new Explanation("k8s.node-cordoned", "Node cordoned",
                        "Someone (or an upgrade or node-repair process) marked the node unschedulable, usually while draining it for maintenance.",
                        ["If no maintenance is going on, check who cordoned it."], describe))
                { ObjectKind = "Node", ObjectName = name };
            }
        }
    }

    // ---- Events -----------------------------------------------------------------------------------------------

    private static IEnumerable<KubeProblem> FromEvents(ClusterSnapshot s, Owners owners, DateTimeOffset now)
    {
        var pods = s.Pods.ToDictionary(p => (p.Metadata.NamespaceProperty, p.Metadata.Name));
        var recent = s.Events
            .Where(e => e.Type == "Warning" && KubeTime.Of(e) is { } at && now - at < RecentEvents)
            .GroupBy(e => (e.Reason, e.InvolvedObject?.Kind, e.InvolvedObject?.NamespaceProperty, e.InvolvedObject?.Name));

        foreach (var group in recent)
        {
            var (reason, kind, ns, name) = group.Key;
            if (name is null || ns is null)
                continue;
            var count = group.Sum(e => Math.Max(1, e.Count ?? 1));
            var latest = group.MaxBy(KubeTime.Of)!;
            var workload = kind == "Pod" && pods.TryGetValue((ns, name), out var pod) ? owners.WorkloadOf(pod) : null;
            var describe = s.Kubectl($"-n {ns} describe {kind?.ToLowerInvariant()} {name}");

            KubeProblem Problem(string rule, string title, string detail, Explanation why) =>
                new($"{rule}|{ns}/{kind}/{name}", Severity.Warning, title, detail, why)
                { Namespace = ns, ObjectKind = kind ?? "", ObjectName = name, Workload = workload };

            switch (reason)
            {
                case "FailedMount" or "FailedAttachVolume":
                    yield return Problem("k8s.failed-mount", $"{name} can't mount a volume", latest.Message ?? "",
                        new Explanation("k8s.failed-mount", "Volume won't mount",
                            "A volume the pod needs can't be attached or mounted: a missing secret/config map, a disk still attached to another node, or a storage driver problem.",
                            ["Read the full event message: it names the volume.", "Check the referenced secret, config map or PVC exists."], describe));
                    break;

                case "Unhealthy" when count >= ProbeFailureThreshold:
                    var message = latest.Message ?? "";
                    var probe = message.StartsWith("Liveness", StringComparison.OrdinalIgnoreCase) ? "liveness"
                        : message.StartsWith("Startup", StringComparison.OrdinalIgnoreCase) ? "startup" : "readiness";
                    yield return Problem($"k8s.probe-{probe}", $"{name}: {probe} probe failing",
                        $"Failed {count} times in the last {RecentEvents.TotalMinutes:0} minutes: {message}",
                        new Explanation("k8s.probe-failing", $"{char.ToUpperInvariant(probe[0])}{probe[1..]} probe failing", probe switch
                            {
                                "liveness" => "Kubernetes restarts the container when its liveness probe keeps failing. The app may be hung, overloaded, or the probe's timeout too short.",
                                "startup" => "The app isn't finishing startup within the startup probe's allowance; it'll be restarted.",
                                _ => "The pod gets no traffic until its readiness probe passes. The app may be slow to start, overloaded, or a dependency it checks is down.",
                            },
                            ["Run the probe's request yourself against the pod.", "Check the probe's path, port and timeouts match the app."], describe));
                    break;

                case "FailedCreate":
                    yield return Problem("k8s.failed-create", $"{name} can't create pods", latest.Message ?? "",
                        new Explanation("k8s.failed-create", "Can't create pods",
                            (latest.Message ?? "").Contains("quota", StringComparison.OrdinalIgnoreCase)
                                ? "A resource quota in the namespace is full, so new pods are refused."
                                : "The API server refused the new pods: usually an admission policy or webhook, or a quota.",
                            ["Read the full message: it names the quota or policy."], describe));
                    break;
            }
        }
    }

    // ---- Workloads --------------------------------------------------------------------------------------------

    private static IEnumerable<KubeProblem> Deployments(ClusterSnapshot s)
    {
        foreach (var d in s.Deployments)
        {
            var ns = d.Metadata.NamespaceProperty;
            var name = d.Metadata.Name;
            var desired = d.Spec?.Replicas ?? 1;
            var workload = new WorkloadRef("Deployment", ns, name);
            var progressing = d.Status?.Conditions?.FirstOrDefault(c => c.Type == "Progressing");
            var available = d.Status?.Conditions?.FirstOrDefault(c => c.Type == "Available");

            if (progressing is { Status: "False", Reason: "ProgressDeadlineExceeded" })
            {
                yield return new KubeProblem($"k8s.rollout-stuck|{ns}/{name}", Severity.Error, $"Rollout of {name} is stuck",
                    $"{d.Status?.UpdatedReplicas ?? 0} of {desired} pods are on the new version. {progressing.Message}",
                    new Explanation("k8s.rollout-stuck", "Rollout stuck",
                        "The new pods aren't becoming ready within the progress deadline. They usually crash, fail readiness, can't pull their image, or can't be scheduled; the workload's pods show which.",
                        ["Open the workload and look at its newest pods.", "Roll back if the new version is broken."],
                        s.Kubectl($"-n {ns} rollout status deployment/{name}")))
                { Namespace = ns, ObjectKind = "Deployment", ObjectName = name, Workload = workload };
            }
            else if (available?.Status == "False" && desired > 0)
            {
                yield return new KubeProblem($"k8s.unavailable|{ns}/Deployment/{name}", Severity.Warning, $"{name} has too few ready pods",
                    $"{d.Status?.AvailableReplicas ?? 0} of {desired} available. {available.Message}",
                    new Explanation("k8s.unavailable", "Not enough ready pods",
                        "Fewer pods are ready than the deployment needs to be considered available, so it's serving with reduced capacity (or not at all).",
                        ["Look at the workload's pods for the reason."], s.Kubectl($"-n {ns} get deployment {name} -o wide")))
                { Namespace = ns, ObjectKind = "Deployment", ObjectName = name, Workload = workload };
            }
        }
    }

    private static IEnumerable<KubeProblem> StatefulSets(ClusterSnapshot s) =>
        s.StatefulSets
            .Where(x => (x.Status?.ReadyReplicas ?? 0) < (x.Spec?.Replicas ?? 1))
            .Select(x => Underreplicated(s, "StatefulSet", x.Metadata, x.Status?.ReadyReplicas ?? 0, x.Spec?.Replicas ?? 1));

    private static IEnumerable<KubeProblem> DaemonSets(ClusterSnapshot s) =>
        s.DaemonSets
            .Where(x => (x.Status?.NumberUnavailable ?? 0) > 0)
            .Select(x => Underreplicated(s, "DaemonSet", x.Metadata, x.Status!.NumberReady, x.Status.DesiredNumberScheduled));

    private static KubeProblem Underreplicated(ClusterSnapshot s, string kind, V1ObjectMeta meta, int ready, int desired)
    {
        var ns = meta.NamespaceProperty;
        return new KubeProblem($"k8s.unavailable|{ns}/{kind}/{meta.Name}", Severity.Warning, $"{meta.Name} has too few ready pods",
            $"{ready} of {desired} ready.",
            new Explanation("k8s.unavailable", "Not enough ready pods",
                $"Not every pod of the {kind.ToLowerInvariant()} is ready, so it's running with reduced capacity.",
                ["Look at the workload's pods for the reason."], s.Kubectl($"-n {ns} get {kind.ToLowerInvariant()} {meta.Name} -o wide")))
        { Namespace = ns, ObjectKind = kind, ObjectName = meta.Name, Workload = new WorkloadRef(kind, ns, meta.Name) };
    }

    private static IEnumerable<KubeProblem> Autoscalers(ClusterSnapshot s)
    {
        foreach (var hpa in s.Autoscalers)
        {
            var max = hpa.Spec.MaxReplicas;
            var current = hpa.Status?.CurrentReplicas ?? 0;
            if (current < max || max <= (hpa.Spec.MinReplicas ?? 1))
                continue;

            var ns = hpa.Metadata.NamespaceProperty;
            var target = hpa.Spec.ScaleTargetRef;
            yield return new KubeProblem($"k8s.hpa-at-max|{ns}/{hpa.Metadata.Name}", Severity.Warning,
                $"{target.Name} is at its autoscaling maximum",
                $"Running {current} of a maximum {max} replicas; the autoscaler can't add more.",
                new Explanation("k8s.hpa-at-max", "Autoscaler at maximum",
                    $"Demand is at or above what {max} replicas handle, and it can't scale further. Either raise maxReplicas, or find out why load rose.",
                    ["Check the autoscaler's current metrics against its targets."], s.Kubectl($"-n {ns} describe hpa {hpa.Metadata.Name}")))
            {
                Namespace = ns, ObjectKind = target.Kind, ObjectName = target.Name, Workload = new WorkloadRef(target.Kind, ns, target.Name),
            };
        }
    }

    private static IEnumerable<KubeProblem> MixedImages(ClusterSnapshot s, Owners owners)
    {
        var running = s.Pods.Where(p => p.Status?.Phase == "Running" && p.Spec?.Containers?.All(c => !string.IsNullOrEmpty(c.Image)) != false).GroupBy(owners.WorkloadOf)
            .Where(g => g.Key.Kind is "Deployment" or "StatefulSet" or "DaemonSet");

        foreach (var group in running)
        {
            var versions = group
                .GroupBy(p => string.Join(", ", (p.Spec?.Containers ?? []).Select(c => c.Image).Order()))
                .ToList();
            if (versions.Count < 2 || IsRollingOut(s, group.Key))
                continue;

            var w = group.Key;
            yield return new KubeProblem($"k8s.mixed-images|{w.Namespace}/{w.Kind}/{w.Name}", Severity.Warning,
                $"{w.Name} runs mixed image versions",
                string.Join("; ", versions.Select(v => $"{v.Count()} pod(s) on {v.Key}")),
                new Explanation("k8s.mixed-images", "Mixed image versions",
                    "Its pods aren't all running the same images, and no rollout is in progress: a rollout may have been paused or partly failed, or a pod was changed by hand.",
                    ["Check the workload's rollout history.", "Restart the old pods once you know the new version is good."],
                    s.Kubectl($"-n {w.Namespace} rollout history {w.Kind.ToLowerInvariant()}/{w.Name}")))
            { Namespace = w.Namespace, ObjectKind = w.Kind, ObjectName = w.Name, Workload = w };
        }
    }

    private static bool IsRollingOut(ClusterSnapshot s, WorkloadRef w) => w.Kind switch
    {
        // Monitoring doesn't say which revision these are moving to, so mixed images prove nothing.
        "StatefulSet" or "DaemonSet" when s.Monitoring is not null => true,
        "Deployment" => s.Deployments.FirstOrDefault(d => d.Metadata.NamespaceProperty == w.Namespace && d.Metadata.Name == w.Name) is not { } d
                        || d.Status?.ObservedGeneration < d.Metadata.Generation
                        || (d.Status?.UpdatedReplicas ?? 0) < (d.Spec?.Replicas ?? 1)
                        || (d.Status?.Replicas ?? 0) > (d.Spec?.Replicas ?? 1),
        "StatefulSet" => s.StatefulSets.FirstOrDefault(x => x.Metadata.NamespaceProperty == w.Namespace && x.Metadata.Name == w.Name) is not { } st
                         || st.Status?.CurrentRevision != st.Status?.UpdateRevision,
        "DaemonSet" => s.DaemonSets.FirstOrDefault(x => x.Metadata.NamespaceProperty == w.Namespace && x.Metadata.Name == w.Name) is not { } ds
                       || (ds.Status?.UpdatedNumberScheduled ?? 0) < ds.Status?.DesiredNumberScheduled,
        _ => true,
    };

    // ---- Cron jobs --------------------------------------------------------------------------------------------

    private static IEnumerable<KubeProblem> CronJobs(ClusterSnapshot s, DateTimeOffset now)
    {
        foreach (var cron in s.CronJobs)
        {
            var ns = cron.Metadata.NamespaceProperty;
            var name = cron.Metadata.Name;
            var workload = new WorkloadRef("CronJob", ns, name);

            var latest = s.Jobs.Where(j => j.Metadata.NamespaceProperty == ns && Owners.CronJobOf(j) == name)
                .MaxBy(j => j.Metadata.CreationTimestamp);
            if (latest?.Status?.Conditions?.FirstOrDefault(c => c is { Type: "Failed", Status: "True" }) is { } failed)
            {
                yield return new KubeProblem($"k8s.cronjob-failed|{ns}/{name}", Severity.Warning, $"Last run of {name} failed",
                    $"Job {latest.Metadata.Name}: {failed.Reason}. {failed.Message}".Trim(),
                    new Explanation("k8s.cronjob-failed", "Scheduled job failed", failed.Reason switch
                        {
                            "BackoffLimitExceeded" => "Its pod failed on every retry, so the job gave up. The pod's logs say why.",
                            "DeadlineExceeded" => "It ran longer than its activeDeadlineSeconds and was stopped.",
                            _ => $"The job failed: {failed.Message}",
                        },
                        ["Read the failed job's logs."], s.Kubectl($"-n {ns} logs job/{latest.Metadata.Name} --tail=50")))
                { Namespace = ns, ObjectKind = "CronJob", ObjectName = name, Workload = workload };
            }

            if (cron.Spec?.Suspend != true && NextExpectedRun(cron) is { } due && due + Grace(cron) < now)
            {
                yield return new KubeProblem($"k8s.cronjob-overdue|{ns}/{name}", Severity.Warning, $"{name} is overdue",
                    $"Schedule \"{cron.Spec!.Schedule}\" means it should have run at {due:yyyy-MM-dd HH:mm} UTC, but it hasn't since {(KubeTime.Of(cron.Status?.LastScheduleTime) is { } last ? TimeText.Ago(last, now) : "it was created")}.",
                    new Explanation("k8s.cronjob-overdue", "Scheduled job overdue",
                        "Its next run didn't happen: the controller may have skipped it (startingDeadlineSeconds or too many missed runs), or concurrencyPolicy: Forbid is blocking it behind a job that's still running.",
                        ["Check for a still-running job from an earlier run.", "Check the cron job's events."], s.Kubectl($"-n {ns} describe cronjob {name}")))
                { Namespace = ns, ObjectKind = "CronJob", ObjectName = name, Workload = workload };
            }
        }
    }

    /// <summary>The first scheduled time after the last run (or creation), in UTC; null if the schedule can't be read.</summary>
    internal static DateTimeOffset? NextExpectedRun(V1CronJob cron)
    {
        var schedule = cron.Spec?.Schedule?.Trim();
        if (string.IsNullOrEmpty(schedule))
            return null;

        var zoneId = cron.Spec!.TimeZone;
        if (schedule.StartsWith("CRON_TZ=", StringComparison.Ordinal) || schedule.StartsWith("TZ=", StringComparison.Ordinal))
        {
            var space = schedule.IndexOf(' ');
            zoneId = schedule[(schedule.IndexOf('=') + 1)..space];
            schedule = schedule[(space + 1)..].Trim();
        }

        try
        {
            var zone = zoneId is null ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(zoneId);
            var from = KubeTime.Of(cron.Status?.LastScheduleTime) ?? KubeTime.Of(cron.Metadata.CreationTimestamp);
            if (from is null)
                return null;
            var next = CronExpression.Parse(schedule).GetNextOccurrence(from.Value.UtcDateTime, zone);
            return next is { } n ? new DateTimeOffset(n, TimeSpan.Zero) : null;
        }
        catch (Exception ex) when (ex is CronFormatException or TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return null;
        }
    }

    private static TimeSpan Grace(V1CronJob cron) =>
        TimeSpan.FromSeconds(Math.Max(600, cron.Spec?.StartingDeadlineSeconds ?? 0));

    private static bool ContainsAny(string text, params string[] parts) =>
        parts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
}
