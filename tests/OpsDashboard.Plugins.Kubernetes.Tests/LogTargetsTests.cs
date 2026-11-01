using OpsDashboard.Plugins.Kubernetes.Logs;
using OpsDashboard.Ui;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

public sealed class LogTargetsTests
{
    private static readonly LogTargets Targets = LogTargets.For("prod",
        [new LogWorkload("deployment", "shop", "orders-api"), new LogWorkload("deployment", "shop", "orders-worker"), new LogWorkload("stateful set", "shop", "idle-db")],
        [new LogPod("shop", "orders-api-7d9f8c6b5d-x2kqp"), new LogPod("shop", "orders-api-7d9f8c6b5d-p9m4z"), new LogPod("shop", "orders-worker-5c8b7d9f4-aa1bb")]);

    [Fact]
    public void Workloads_come_first_with_their_running_pod_counts()
    {
        Assert.Equal(new Suggestion("orders-api", "deployment · shop · prod · 2 pods"), Targets.Suggestions[0]);
        Assert.Equal(new Suggestion("orders-worker", "deployment · shop · prod · 1 pod"), Targets.Suggestions[1]);
        Assert.Equal("idle-db", Targets.Suggestions[2].Value);
        Assert.Contains(new Suggestion("orders-api-7d9f8c6b5d-x2kqp", "pod · shop · prod"), Targets.Suggestions);
    }

    [Fact]
    public void Match_counts_describe_what_would_be_followed()
    {
        Assert.Equal("matches 3 running pods", Targets.Describe("orders"));
        Assert.Equal("matches 1 running pod", Targets.Describe("WORKER"));
        Assert.Equal("no running pod's name contains this (yet)", Targets.Describe("payments"));
        Assert.Equal("", Targets.Describe(" "));

        var both = LogTargets.Combine([Targets, LogTargets.For("dr", [], [new LogPod("shop", "orders-api-1")])]);
        Assert.Equal("matches 3 running pods in 2 clusters", both.Describe("orders-api"));
    }

    [Fact]
    public void Suggestions_starting_with_the_text_come_first_then_shorter_ones()
    {
        var items = new[] { new Suggestion("web-orders"), new Suggestion("orders-api-long"), new Suggestion("orders-api"), new Suggestion("payments"), new Suggestion("ORDERS-API") };

        var shown = Suggestions.Filter(items, "orders", 10).Select(s => s.Value);

        Assert.Equal(["orders-api", "orders-api-long", "web-orders"], shown);
        Assert.Equal(2, Suggestions.Filter(items, "", 2).Count);
    }
}
