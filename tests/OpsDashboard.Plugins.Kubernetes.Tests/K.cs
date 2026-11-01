using k8s.Models;
using OpsDashboard.Core.Providers;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

/// <summary>Small builders for Kubernetes objects in tests.</summary>
internal static class K
{
    public static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    public const string Ns = "shop";

    public static readonly KubernetesCluster Cluster = new("kubeconfig", "kubeconfig:test", "test", "kubeconfig") { Context = "test" };

    public static ClusterSnapshot Snapshot(
        IEnumerable<V1Pod>? pods = null, IEnumerable<V1Node>? nodes = null, IEnumerable<V1Deployment>? deployments = null,
        IEnumerable<V1ReplicaSet>? replicaSets = null, IEnumerable<V1Job>? jobs = null, IEnumerable<V1CronJob>? cronJobs = null,
        IEnumerable<Corev1Event>? events = null, IEnumerable<V2HorizontalPodAutoscaler>? autoscalers = null,
        IEnumerable<V1Ingress>? ingresses = null, IEnumerable<V1Service>? services = null, IEnumerable<V1EndpointSlice>? slices = null) =>
        new(Cluster, Now)
        {
            Pods = [.. pods ?? []],
            Nodes = [.. nodes ?? []],
            Deployments = [.. deployments ?? []],
            ReplicaSets = [.. replicaSets ?? []],
            Jobs = [.. jobs ?? []],
            CronJobs = [.. cronJobs ?? []],
            Events = [.. events ?? []],
            Autoscalers = [.. autoscalers ?? []],
            Ingresses = [.. ingresses ?? []],
            Services = [.. services ?? []],
            EndpointSlices = [.. slices ?? []],
        };

    public static V1ObjectMeta Meta(string name, string? owner = null, string ownerKind = "ReplicaSet", DateTimeOffset? created = null) => new()
    {
        Name = name,
        NamespaceProperty = Ns,
        Uid = Guid.NewGuid().ToString(),
        CreationTimestamp = (created ?? Now.AddHours(-1)).UtcDateTime,
        OwnerReferences = owner is null ? null : [new V1OwnerReference { ApiVersion = "v1", Kind = ownerKind, Name = owner, Uid = "uid", Controller = true }],
    };

    public static V1Pod Pod(string name, string? owner = "web-rs", string phase = "Running", params V1ContainerStatus[] statuses) => new()
    {
        Metadata = Meta(name, owner),
        Spec = new V1PodSpec
        {
            NodeName = "node-1",
            Containers = [new V1Container { Name = "app", Image = "shop/web:1.0", Resources = new V1ResourceRequirements { Limits = new Dictionary<string, ResourceQuantity> { ["memory"] = new("256Mi") } } }],
        },
        Status = new V1PodStatus { Phase = phase, ContainerStatuses = statuses.Length > 0 ? statuses : [Running()] },
    };

    public static V1ContainerStatus Running(string name = "app") =>
        new() { Image = "shop/web:1.0", ImageID = "", Name = name, Ready = true, RestartCount = 0, State = new V1ContainerState { Running = new V1ContainerStateRunning { StartedAt = Now.AddMinutes(-30).UtcDateTime } } };

    public static V1ContainerStatus Waiting(string reason, string? message = null, V1ContainerStateTerminated? last = null, int restarts = 4) =>
        new() { Image = "shop/web:1.0", ImageID = "", Name = "app", Ready = false, RestartCount = restarts,
            State = new V1ContainerState { Waiting = new V1ContainerStateWaiting { Message = message, Reason = reason } },
            LastState = last is null ? null : new V1ContainerState { Terminated = last },
        };

    public static V1ContainerStateTerminated Terminated(int exitCode, string? reason = null, DateTimeOffset? finished = null) =>
        new() { ExitCode = exitCode, Reason = reason, FinishedAt = (finished ?? Now.AddMinutes(-5)).UtcDateTime };

    public static V1ReplicaSet ReplicaSet(string name, string deployment) => new() { Metadata = Meta(name, deployment, "Deployment") };

    public static V1Deployment Deployment(string name, int replicas = 2, Action<V1DeploymentStatus>? status = null)
    {
        var s = new V1DeploymentStatus { Replicas = replicas, ReadyReplicas = replicas, AvailableReplicas = replicas, UpdatedReplicas = replicas, ObservedGeneration = 1 };
        status?.Invoke(s);
        var meta = Meta(name);
        meta.Generation = 1;
        return new V1Deployment { Metadata = meta, Spec = new V1DeploymentSpec { Replicas = replicas, Selector = new V1LabelSelector(), Template = new V1PodTemplateSpec() }, Status = s };
    }

    public static Corev1Event Event(string reason, string kind, string name, string message, int count = 1, string type = "Warning", DateTimeOffset? at = null) => new()
    {
        Metadata = new V1ObjectMeta { Uid = Guid.NewGuid().ToString(), NamespaceProperty = Ns },
        InvolvedObject = new V1ObjectReference { Kind = kind, Name = name, NamespaceProperty = Ns },
        Reason = reason,
        Message = message,
        Count = count,
        Type = type,
        LastTimestamp = (at ?? Now.AddMinutes(-2)).UtcDateTime,
    };
}
