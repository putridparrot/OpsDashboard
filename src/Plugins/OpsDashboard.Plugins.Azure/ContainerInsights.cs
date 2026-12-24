using Azure.Core;
using Azure.Monitor.Query;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// AKS clusters as Container Insights recorded them. Queries run against the cluster's own resource id, so Azure Monitor limits
/// the (often shared) Log Analytics workspace to that cluster, and read access to the cluster is what's needed.
/// </summary>
public sealed class ContainerInsights : IClusterMonitoringProvider
{
    /// <summary>Log Analytics runs about 5 queries at once per user; leave some for the pages.</summary>
    private readonly SemaphoreSlim _gate = new(3);
    private readonly Func<string, string, TimeSpan, CancellationToken, Task<IReadOnlyList<LogRow>>> _query;

    public ContainerInsights(TokenCredential credential)
    {
        var logs = new LogsQueryClient(credential);
        _query = async (resourceId, kql, range, ct) =>
        {
            var table = (await logs.QueryResourceAsync(new ResourceIdentifier(resourceId), kql, new QueryTimeRange(range), cancellationToken: ct)).Value.Table;
            var columns = table.Columns.Select(c => c.Name).ToList();
            return table.Rows.Select(row => new LogRow(Enumerable.Range(0, columns.Count).ToDictionary(i => columns[i], i => (object?)row[i]))).ToList();
        };
    }

    internal ContainerInsights(Func<string, string, TimeSpan, CancellationToken, Task<IReadOnlyList<LogRow>>> query) => _query = query;

    public string Provider => ProviderNames.Azure;

    public async Task<MonitoredCluster> ReadAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        var state = ContainerInsightsKql.StateWindow + TimeSpan.FromHours(1);
        var containers = RunAsync(cluster, ContainerInsightsKql.Containers, state, cancellationToken);
        var nodes = RunAsync(cluster, ContainerInsightsKql.Nodes, state, cancellationToken);
        var events = RunAsync(cluster, ContainerInsightsKql.Events, ContainerInsightsKql.EventWindow + TimeSpan.FromHours(1), cancellationToken);
        var replicas = RunAsync(cluster, ContainerInsightsKql.Replicas, state, cancellationToken);
        await Task.WhenAll(containers, nodes, events, replicas);

        return new MonitoredCluster(
            containers.Result.Select(ContainerInsightsKql.ToContainer).ToList(),
            nodes.Result.Select(ContainerInsightsKql.ToNode).ToList(),
            events.Result.Select(ContainerInsightsKql.ToEvent).ToList())
        {
            Deployments = replicas.Result.Where(r => r.Str("Name") == ContainerInsightsKql.DeploymentMetric).Select(ContainerInsightsKql.ToDeployment).ToList(),
            Autoscalers = replicas.Result.Where(r => r.Str("Name") == ContainerInsightsKql.AutoscalerMetric).Select(ContainerInsightsKql.ToAutoscaler).ToList(),
        };
    }

    public async Task<IReadOnlyList<MonitoredLogLine>> GetLastLogsAsync(KubernetesCluster cluster, string ns, string pod, int maxLines, CancellationToken cancellationToken) =>
        (await RunAsync(cluster, ContainerInsightsKql.LastLogs(ns, pod, maxLines), TimeSpan.FromHours(25), cancellationToken))
            .Select(ContainerInsightsKql.ToLine).OrderBy(l => l.At).ToList();

    public async Task<MonitoredLogs> GetNewLogsAsync(KubernetesCluster cluster, string podNameContains, DateTimeOffset arrivedAfter, CancellationToken cancellationToken)
    {
        var rows = await RunAsync(cluster, ContainerInsightsKql.NewLogs(podNameContains, arrivedAfter), TimeSpan.FromHours(2), cancellationToken);
        return new MonitoredLogs(
            rows.Select(ContainerInsightsKql.ToLine).OrderBy(l => l.At).ToList(),
            rows.Count == 0 ? arrivedAfter : rows.Max(r => r.Time("ingested")),
            rows.Count >= ContainerInsightsKql.MostNewLines);
    }

    public IReadOnlyList<string> Commands(KubernetesCluster cluster) =>
    [
        $"az aks show --ids {cluster.Id} --query \"{{addon:addonProfiles.omsagent, profile:azureMonitorProfile.containerInsights}}\"",
        Command(cluster, "KubePodInventory | where TimeGenerated > ago(15m) | summarize arg_max(TimeGenerated, *) by PodUid, ContainerName | project TimeGenerated, Namespace, Name, PodStatus, ContainerStatus, ContainerStatusReason, ContainerRestartCount"),
        Command(cluster, "KubeEvents | where TimeGenerated > ago(1h) | project LastSeen, Namespace, ObjectKind, Name, Reason, Message, Count"),
    ];

    private static string Command(KubernetesCluster cluster, string kql) =>
        $"az rest --method post --url \"https://api.loganalytics.io/v1{cluster.Id}/query\" --resource https://api.loganalytics.io --body '{{\"query\":\"{kql}\"}}'";

    private async Task<IReadOnlyList<LogRow>> RunAsync(KubernetesCluster cluster, string kql, TimeSpan range, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await _query(cluster.Id, kql, range, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// The Container Insights queries and how their rows are read. Pure, so it's unit tested. ContainerInventory also has every
/// container's environment variables; they're never asked for.
/// </summary>
internal static class ContainerInsightsKql
{
    /// <summary>Long enough to tell "nothing collected" from "stopped collecting a while ago".</summary>
    public static readonly TimeSpan StateWindow = TimeSpan.FromHours(2);
    public static readonly TimeSpan EventWindow = TimeSpan.FromHours(24);
    public const int MostNewLines = 2000;
    public const string DeploymentMetric = "kube_deployment_status_replicas_ready";
    public const string AutoscalerMetric = "kube_hpa_status_current_replicas";

    public const string Containers = """
        let images = union isfuzzy=true
            (datatable(ContainerID: string, Image: string, ImageTag: string, Repository: string)[]),
            (ContainerInventory | where TimeGenerated > ago(2h) | summarize arg_max(TimeGenerated, Image, ImageTag, Repository) by ContainerID
             | project ContainerID, Image, ImageTag, Repository);
        KubePodInventory
        | where TimeGenerated > ago(2h)
        | summarize arg_max(TimeGenerated, Namespace, Name, ControllerKind, ControllerName, Computer, PodStatus, ContainerStatus, ContainerStatusReason,
                            ContainerRestartCount, PodCreationTimeStamp, ContainerCreationTimeStamp, ContainerLastStatus, ContainerID) by PodUid, ContainerName
        | join kind=leftouter images on ContainerID
        | extend last = parse_json(tostring(ContainerLastStatus))
        | project seen = TimeGenerated, PodUid, Namespace, pod = Name, ControllerKind, ControllerName, node = Computer, PodStatus,
                  container = iff(ContainerName has "/", tostring(split(ContainerName, "/")[1]), ContainerName), ContainerStatus, reason = ContainerStatusReason,
                  restarts = ContainerRestartCount, created = PodCreationTimeStamp, started = ContainerCreationTimeStamp,
                  lastReason = tostring(last.reason), lastFinished = todatetime(last.finishedAt), Image, ImageTag, Repository
        """;

    public const string Nodes = """
        KubeNodeInventory
        | where TimeGenerated > ago(2h)
        | summarize arg_max(TimeGenerated, Status, KubeletVersion) by Computer
        | project seen = TimeGenerated, Computer, Status, KubeletVersion
        """;

    /// <summary>An event is stored again each time it repeats, with a growing count: keep the latest.</summary>
    public const string Events = """
        KubeEvents
        | where TimeGenerated > ago(24h)
        | extend at = coalesce(LastSeen, TimeGenerated), since = coalesce(FirstSeen, TimeGenerated)
        | summarize arg_max(at, Count) by since, Namespace, ObjectKind, Name, KubeEventType, Reason, Message
        | top 5000 by at desc
        """;

    public const string Replicas = $"""
        InsightsMetrics
        | where TimeGenerated > ago(2h) and Namespace == "container.azm.ms/kubestate" and Name in ("{DeploymentMetric}", "{AutoscalerMetric}")
        | extend tags = parse_json(Tags)
        | extend ns = tostring(tags.k8sNamespace), objectName = iff(Name == "{DeploymentMetric}", tostring(tags.deployment), tostring(tags.hpa))
        | summarize arg_max(TimeGenerated, Val, tags) by Name, ns, objectName
        | project seen = TimeGenerated, Name, ns, objectName, value = Val, desired = toint(tags.spec_replicas), updated = toint(tags.status_replicas_updated),
                  available = toint(tags.status_replicas_available), created = todatetime(tags.creationTime), minimum = toint(tags.spec_min_replicas),
                  maximum = toint(tags.spec_max_replicas), targetKind = tostring(tags.targetKind), targetName = tostring(tags.targetName)
        """;

    public static string LastLogs(string ns, string pod, int maxLines) => $"""
        union isfuzzy=true
            (ContainerLogV2
             | where TimeGenerated > ago(24h) and PodNamespace == {ResourceGraph.Literal(ns)} and PodName == {ResourceGraph.Literal(pod)}
             | project TimeGenerated, ns = PodNamespace, pod = PodName, container = ContainerName, message = tostring(LogMessage)),
            (ContainerLog
             | where TimeGenerated > ago(24h)
             | join kind=inner (KubePodInventory | where TimeGenerated > ago(24h) and Namespace == {ResourceGraph.Literal(ns)} and Name == {ResourceGraph.Literal(pod)}
                                | distinct ContainerID, ns = Namespace, pod = Name, container = tostring(split(ContainerName, "/")[1])) on ContainerID
             | project TimeGenerated, ns, pod, container, message = LogEntry)
        | top {maxLines} by TimeGenerated desc
        """;

    /// <summary>By when lines arrived rather than when they were written: they arrive minutes late, and not in order.</summary>
    public static string NewLogs(string podNameContains, DateTimeOffset arrivedAfter)
    {
        var after = $"datetime({arrivedAfter.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffffffZ})";
        var pod = ResourceGraph.Literal(podNameContains.Trim());
        return $"""
            union isfuzzy=true
                (ContainerLogV2
                 | where TimeGenerated > ago(1h) and ingestion_time() > {after} and PodName contains {pod}
                 | project TimeGenerated, ingested = ingestion_time(), ns = PodNamespace, pod = PodName, container = ContainerName, message = tostring(LogMessage)),
                (ContainerLog
                 | where TimeGenerated > ago(1h) and ingestion_time() > {after}
                 | extend ingested = ingestion_time()
                 | join kind=inner (KubePodInventory | where TimeGenerated > ago(1h) and Name contains {pod}
                                    | distinct ContainerID, ns = Namespace, pod = Name, container = tostring(split(ContainerName, "/")[1])) on ContainerID
                 | project TimeGenerated, ingested, ns, pod, container, message = LogEntry)
            | top {MostNewLines} by ingested desc
            """;
    }

    public static MonitoredContainer ToContainer(LogRow r) => new(r.Str("Namespace"), r.Str("pod"), r.Str("container"), r.Time("seen"))
    {
        PodUid = r.Str("PodUid"),
        ControllerKind = r.Str("ControllerKind"),
        ControllerName = r.Str("ControllerName"),
        Node = r.Str("node"),
        PodStatus = r.Str("PodStatus"),
        State = r.Str("ContainerStatus"),
        Reason = r.Str("reason"),
        Restarts = (int)r.Long("restarts"),
        LastReason = r.Str("lastReason"),
        LastFinished = Optional(r, "lastFinished"),
        Started = Optional(r, "started"),
        PodCreated = Optional(r, "created"),
        Image = Image(r.Str("Repository"), r.Str("Image"), r.Str("ImageTag")),
    };

    /// <summary>The conditions that are true, comma separated; empty when none is (so not Ready either).</summary>
    public static MonitoredNode ToNode(LogRow r) =>
        new(r.Str("Computer"), r.Str("Status").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), r.Str("KubeletVersion"), r.Time("seen"));

    public static MonitoredEvent ToEvent(LogRow r) =>
        new(r.Str("Namespace"), r.Str("ObjectKind"), r.Str("Name"), r.Str("KubeEventType"), r.Str("Reason"), r.Str("Message"),
            (int)Math.Clamp(r.Long("Count"), 1, int.MaxValue), Optional(r, "since"), r.Time("at"));

    public static MonitoredDeployment ToDeployment(LogRow r) =>
        new(r.Str("ns"), r.Str("objectName"), (int)r.Long("desired"), (int)r.Long("value"), (int)r.Long("updated"), (int)r.Long("available"), Optional(r, "created"), r.Time("seen"));

    public static MonitoredAutoscaler ToAutoscaler(LogRow r) =>
        new(r.Str("ns"), r.Str("objectName"), r.Str("targetKind"), r.Str("targetName"), (int)r.Long("minimum"), (int)r.Long("maximum"), (int)r.Long("value"), r.Time("seen"));

    public static MonitoredLogLine ToLine(LogRow r) => new(r.Str("ns"), r.Str("pod"), r.Str("container"), r.Time("TimeGenerated"), r.Str("message").TrimEnd());

    internal static string Image(string repository, string image, string tag) =>
        image.Length == 0 ? "" : $"{(repository.Length > 0 ? repository + "/" : "")}{image}{(tag.Length > 0 ? ":" + tag : "")}";

    private static DateTimeOffset? Optional(LogRow r, string column) => r.Time(column) is var t && t == default ? null : t;
}
