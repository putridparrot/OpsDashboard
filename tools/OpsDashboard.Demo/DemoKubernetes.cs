namespace OpsDashboard.Demo;

/// <summary>One cluster, read through monitoring because there is no API to connect to.</summary>
public sealed class DemoClusters : IKubernetesClusterProvider
{
    public string Provider => "azure";
    public Task<ProviderResult<IReadOnlyList<KubernetesCluster>>> ListClustersAsync(IReadOnlyList<CloudScope> s, CancellationToken c) => Shop.Ok(
        new KubernetesCluster("azure", Shop.Id("Microsoft.ContainerService/managedClusters", "shop-aks"), "shop-aks", "AKS") { Location = "uksouth", Version = "1.34.2", EnvironmentName = "prod", Context = "shop-aks", MonitoringSource = "Container Insights", ApiSupported = false });
    public Task<KubernetesConnection> ConnectAsync(KubernetesCluster k, CancellationToken c) => throw new NotSupportedException();
}

public sealed class DemoClusterMonitoring : IClusterMonitoringProvider
{
    public string Provider => "azure";
    static IEnumerable<MonitoredContainer> D(string name, int n, string tag, string state = "running", string reason = "", int restarts = 0, string last = "", double age = 9000) => Enumerable.Range(0, n).Select(i => new MonitoredContainer("shop", $"{name}-7c9d5b8f6d-{"bcdfghj"[i]}x{i + 2}kz", name, Shop.Now)
    { PodUid = name + i, ControllerKind = "ReplicaSet", ControllerName = $"{name}-7c9d5b8f6d", Node = $"aks-pool-{i % 3}", PodStatus = "Running", State = state, Reason = reason, Restarts = restarts, LastReason = last, LastFinished = restarts > 0 ? Shop.Ago(4) : null, Started = Shop.Ago(age), PodCreated = Shop.Ago(age), Image = $"shop.azurecr.io/{name}:{tag}" });
    static MonitoredDeployment P(string n, int want, int ready) => new("shop", n, want, ready, want, ready, Shop.Ago(90000), Shop.Now);
    public Task<MonitoredCluster> ReadAsync(KubernetesCluster k, CancellationToken c) => Task.FromResult(new MonitoredCluster(
        [.. D("storefront", 3, "5.0.4"), .. D("catalog-api", 3, "7.12.0"), .. D("orders-api", 3, "3.1.0"), .. D("payments-api", 2, "2.4.1", "waiting", "CrashLoopBackOff", 9, "Error", 48), .. D("report-builder", 1, "1.3.0", "running", "", 4, "OOMKilled", 700)],
        [.. Enumerable.Range(0, 3).Select(i => new MonitoredNode($"aks-pool-{i}", ["Ready"], "1.34.2", Shop.Now))],
        [new("shop", "Pod", "payments-api-7c9d5b8f6d-bx2kz", "Warning", "BackOff", "Back-off restarting failed container payments-api", 41, Shop.Ago(44), Shop.Ago(2)), new("shop", "Pod", "payments-api-7c9d5b8f6d-bx2kz", "Warning", "Unhealthy", "Readiness probe failed: HTTP probe failed with statuscode: 503", 18, Shop.Ago(46), Shop.Ago(3))])
    { Deployments = [P("storefront", 3, 3), P("catalog-api", 3, 3), P("orders-api", 3, 3), P("payments-api", 2, 0), P("report-builder", 1, 1)], Autoscalers = [new("shop", "catalog-api", "Deployment", "catalog-api", 2, 6, 3, Shop.Now)] });
    public Task<IReadOnlyList<MonitoredLogLine>> GetLastLogsAsync(KubernetesCluster k, string ns, string pod, int max, CancellationToken c) => Task.FromResult<IReadOnlyList<MonitoredLogLine>>([new(ns, pod, "payments-api", Shop.Ago(5), "info: Starting payments-api 2.4.1"), new(ns, pod, "payments-api", Shop.Ago(5), "fail: Microsoft.Data.SqlClient.SqlException: Login failed for user 'payments-api'.")]);
    public Task<MonitoredLogs> GetNewLogsAsync(KubernetesCluster k, string p, DateTimeOffset a, CancellationToken c) => Task.FromResult(new MonitoredLogs([], Shop.Now, false));
    public IReadOnlyList<string> Commands(KubernetesCluster k) => ["kubectl --context shop-aks get pods -A"];
}
