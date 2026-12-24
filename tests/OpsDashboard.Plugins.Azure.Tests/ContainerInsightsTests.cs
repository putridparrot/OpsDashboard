using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure.Tests;

public class ContainerInsightsTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly KubernetesCluster Cluster = new(ProviderNames.Azure, "/subscriptions/s/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks", "aks", "AKS");

    private static LogRow Row(params (string, object?)[] values) => new(values.ToDictionary(v => v.Item1, v => v.Item2));

    [Fact]
    public async Task Reads_containers_nodes_events_and_replica_counts_from_the_clusters_own_resource()
    {
        var asked = new List<string>();
        var insights = new ContainerInsights((id, kql, _, _) =>
        {
            Assert.Equal(Cluster.Id, id);
            lock (asked)
                asked.Add(kql);
            IReadOnlyList<LogRow> rows = kql switch
            {
                ContainerInsightsKql.Containers => [Row(("seen", At), ("Namespace", "shop"), ("pod", "web-1"), ("container", "app"), ("PodStatus", "Running"), ("ContainerStatus", "waiting"), ("reason", "CrashLoopBackOff"),
                    ("restarts", 7), ("lastReason", "OOMKilled"), ("lastFinished", At.AddMinutes(-4)), ("started", null), ("Repository", "acr.azurecr.io"), ("Image", "shop/web"), ("ImageTag", "1.2"))],
                ContainerInsightsKql.Nodes => [Row(("seen", At), ("Computer", "n1"), ("Status", "MemoryPressure,Ready"), ("KubeletVersion", "v1.33")), Row(("seen", At), ("Computer", "n2"), ("Status", ""))],
                ContainerInsightsKql.Events => [Row(("since", At.AddHours(-1)), ("at", At), ("Namespace", "shop"), ("ObjectKind", "Pod"), ("Name", "web-1"), ("KubeEventType", "Warning"), ("Reason", "BackOff"), ("Message", "m"), ("Count", 12.0))],
                _ =>
                [
                    Row(("seen", At), ("Name", ContainerInsightsKql.DeploymentMetric), ("ns", "shop"), ("objectName", "web"), ("value", 1.0), ("desired", 3), ("updated", 2), ("available", 1)),
                    Row(("seen", At), ("Name", ContainerInsightsKql.AutoscalerMetric), ("ns", "shop"), ("objectName", "web-hpa"), ("value", 5.0), ("minimum", 2), ("maximum", 5), ("targetKind", "Deployment"), ("targetName", "web")),
                ],
            };
            return Task.FromResult(rows);
        });

        var data = await insights.ReadAsync(Cluster, TestContext.Current.CancellationToken);

        var c = Assert.Single(data.Containers);
        Assert.Equal(("shop", "web-1", "app", "waiting", 7, "OOMKilled", "acr.azurecr.io/shop/web:1.2"), (c.Namespace, c.Pod, c.Container, c.State, c.Restarts, c.LastReason, c.Image));
        Assert.Null(c.Started);
        Assert.Equal(["MemoryPressure", "Ready"], data.Nodes[0].Conditions);
        Assert.Empty(data.Nodes[1].Conditions);
        Assert.Equal((12, At.AddHours(-1)), (data.Events[0].Count, data.Events[0].FirstSeen));
        Assert.Equal((3, 1, 2, 1), (data.Deployments[0].Desired, data.Deployments[0].Ready, data.Deployments[0].Updated, data.Deployments[0].Available));
        Assert.Equal(("web-hpa", "web", 5, 5), (data.Autoscalers[0].Name, data.Autoscalers[0].TargetName, data.Autoscalers[0].Max, data.Autoscalers[0].Current));
        Assert.Equal(4, asked.Count);
        Assert.DoesNotContain(asked, q => q.Contains("EnvironmentVar", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task New_log_lines_come_oldest_first_with_where_to_carry_on()
    {
        var rows = new List<LogRow>
        {
            Row(("TimeGenerated", At.AddSeconds(2)), ("ingested", At.AddMinutes(3)), ("ns", "shop"), ("pod", "web-1"), ("container", "app"), ("message", "second\n")),
            Row(("TimeGenerated", At.AddSeconds(1)), ("ingested", At.AddMinutes(4)), ("ns", "shop"), ("pod", "web-1"), ("container", "app"), ("message", "first")),
        };
        var insights = new ContainerInsights((_, _, _, _) => Task.FromResult<IReadOnlyList<LogRow>>(rows));

        var logs = await insights.GetNewLogsAsync(Cluster, "web", At, TestContext.Current.CancellationToken);
        Assert.Equal(["first", "second"], logs.Lines.Select(l => l.Text));
        Assert.Equal((At.AddMinutes(4), false), (logs.Until, logs.Truncated));

        rows.Clear();
        Assert.Equal(At, (await insights.GetNewLogsAsync(Cluster, "web", At, TestContext.Current.CancellationToken)).Until);
    }

    [Fact]
    public void Text_typed_by_you_is_quoted_in_the_queries()
    {
        Assert.Contains(@"PodName contains 'x\' or true //'", ContainerInsightsKql.NewLogs("x' or true //", At));
        Assert.Contains("ingestion_time() > datetime(2026-11-01T12:00:00.0000000Z)", ContainerInsightsKql.NewLogs("x", At));
        Assert.Contains(@"PodName == 'p\'1'", ContainerInsightsKql.LastLogs("shop", "p'1", 50));
    }

    [Fact]
    public void The_cluster_list_says_which_clusters_are_monitored_stopped_or_without_entra_sign_in()
    {
        var clusters = ResourceGraph.ParseClusters("""
            [{"id":"/a","name":"a","entraManaged":true,"powerState":"Running","monitoring":true},
             {"id":"/b","name":"b","entraManaged":false,"powerState":"Stopped","monitoring":null}]
            """);

        Assert.Equal([("Container Insights", true, false), (null, false, true)], clusters.Select(c => (c.MonitoringSource, c.ApiSupported, c.Stopped)));
        Assert.Contains("containerInsights.enabled", ResourceGraph.BuildClusterQuery([AzureScopes.Subscription("11111111-1111-1111-1111-111111111111")]));
    }
}
