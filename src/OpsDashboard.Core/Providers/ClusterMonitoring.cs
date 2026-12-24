namespace OpsDashboard.Core.Providers;

/// <summary>One container's latest state, as a cloud's cluster monitoring recorded it (or a pod with no containers yet, when <see cref="Container"/> is empty).</summary>
public sealed record MonitoredContainer(string Namespace, string Pod, string Container, DateTimeOffset SeenAt)
{
    public string PodUid { get; init; } = "";
    public string ControllerKind { get; init; } = "";
    public string ControllerName { get; init; } = "";
    public string Node { get; init; } = "";

    /// <summary>The pod's phase, or "Terminating".</summary>
    public string PodStatus { get; init; } = "";

    /// <summary>running, waiting or terminated.</summary>
    public string State { get; init; } = "";
    public string Reason { get; init; } = "";
    public int Restarts { get; init; }
    public string LastReason { get; init; } = "";
    public DateTimeOffset? LastFinished { get; init; }
    public DateTimeOffset? Started { get; init; }
    public DateTimeOffset? PodCreated { get; init; }

    /// <summary>Empty when it isn't known.</summary>
    public string Image { get; init; } = "";
}

/// <param name="Conditions">The node conditions that are true, e.g. Ready, MemoryPressure.</param>
public sealed record MonitoredNode(string Name, IReadOnlyList<string> Conditions, string Version, DateTimeOffset SeenAt);

public sealed record MonitoredEvent(string Namespace, string Kind, string Name, string Type, string Reason, string Message, int Count, DateTimeOffset? FirstSeen, DateTimeOffset LastSeen);

public sealed record MonitoredDeployment(string Namespace, string Name, int Desired, int Ready, int Updated, int Available, DateTimeOffset? Created, DateTimeOffset SeenAt);

public sealed record MonitoredAutoscaler(string Namespace, string Name, string TargetKind, string TargetName, int Min, int Max, int Current, DateTimeOffset SeenAt);

/// <summary>What monitoring recorded about a cluster lately: the latest row per object, including ones that have gone since.</summary>
public sealed record MonitoredCluster(IReadOnlyList<MonitoredContainer> Containers, IReadOnlyList<MonitoredNode> Nodes, IReadOnlyList<MonitoredEvent> Events)
{
    /// <summary>Empty when replica counts aren't collected.</summary>
    public IReadOnlyList<MonitoredDeployment> Deployments { get; init; } = [];
    public IReadOnlyList<MonitoredAutoscaler> Autoscalers { get; init; } = [];
}

public sealed record MonitoredLogLine(string Namespace, string Pod, string Container, DateTimeOffset At, string Text);

/// <param name="Until">Ask for lines after this next time.</param>
/// <param name="Truncated">There were more lines than one answer holds; the newest are here.</param>
public sealed record MonitoredLogs(IReadOnlyList<MonitoredLogLine> Lines, DateTimeOffset Until, bool Truncated);

/// <summary>
/// Reads a cluster from what the cloud's monitoring collected from it (AKS: Container Insights), for clusters whose API can't be
/// reached. Minutes behind and less complete than the API. Read-only.
/// </summary>
public interface IClusterMonitoringProvider
{
    string Provider { get; }

    Task<MonitoredCluster> ReadAsync(KubernetesCluster cluster, CancellationToken cancellationToken);

    /// <summary>A pod's newest log lines, oldest first.</summary>
    Task<IReadOnlyList<MonitoredLogLine>> GetLastLogsAsync(KubernetesCluster cluster, string ns, string pod, int maxLines, CancellationToken cancellationToken);

    /// <summary>Lines from pods whose name contains the text that arrived in monitoring after a time, oldest first. Lines arrive late and out of order.</summary>
    Task<MonitoredLogs> GetNewLogsAsync(KubernetesCluster cluster, string podNameContains, DateTimeOffset arrivedAfter, CancellationToken cancellationToken);

    /// <summary>Read-only commands that show the same data.</summary>
    IReadOnlyList<string> Commands(KubernetesCluster cluster);
}
