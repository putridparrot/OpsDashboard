using OpsDashboard.Core.Model;
using OpsDashboard.Core.Services;

namespace OpsDashboard.Core.Tests;

public sealed class ServiceMapTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static TrafficStats T(long count, long failures = 0, double? p95 = 100) => new(count, failures, p95);

    private static ServiceNode Node(string id, ServiceKind kind = ServiceKind.Service, TrafficStats? now = null, TrafficStats? before = null) =>
        new(id, id, kind, "azure", now ?? T(100), before ?? T(100));

    private static ServiceEdge Edge(string from, string to, TrafficStats? now = null, TrafficStats? before = null) =>
        new(from, to, "HTTP", "azure", now ?? T(100), before ?? T(100));

    [Theory]
    [InlineData(1000, 150, 100.0, 100.0, ServiceHealth.Failing)]
    [InlineData(1000, 30, 100.0, 100.0, ServiceHealth.Degraded)]
    [InlineData(1000, 3, 100.0, 100.0, ServiceHealth.Healthy)]
    [InlineData(20, 4, 100.0, 100.0, ServiceHealth.Healthy)]
    [InlineData(1000, 0, 2500.0, 2400.0, ServiceHealth.Degraded)]
    [InlineData(1000, 0, 700.0, 300.0, ServiceHealth.Degraded)]
    [InlineData(1000, 0, 200.0, 90.0, ServiceHealth.Healthy)]
    public void Verdicts_follow_the_rules(long count, long failures, double p95, double beforeP95, ServiceHealth expected) =>
        Assert.Equal(expected, ServiceRules.Judge(T(count, failures, p95), T(1000, 0, beforeP95)).Health);

    [Fact]
    public void Silent_means_traffic_before_and_none_now()
    {
        var verdict = ServiceRules.Judge(TrafficStats.None, T(340));

        Assert.Equal(ServiceHealth.Silent, verdict.Health);
        Assert.Equal("no traffic now (had 340 before)", Assert.Single(verdict.Reasons));
        Assert.Equal(ServiceHealth.Idle, ServiceRules.Judge(TrafficStats.None, TrafficStats.None).Health);
    }

    [Fact]
    public void Reasons_compare_with_the_previous_window()
    {
        var verdict = ServiceRules.Judge(T(1000, 0, 1800), T(1000, 0, 300));

        Assert.Equal("p95 1.8 s (was 300 ms)", Assert.Single(verdict.Reasons));
    }

    [Fact]
    public void Merging_adds_counts_and_keeps_the_larger_p95()
    {
        var a = new ServiceMap([Node("orders", now: T(100, 1, 200)) with { Origins = ["ai-1"] }], [Edge("orders", "db", T(50, 0, 10))], Hour);
        var b = new ServiceMap([Node("ORDERS", now: T(50, 4, 500)) with { Host = "Kubernetes", Origins = ["ai-2"] }], [Edge("orders", "db", T(25, 1, 30))], Hour);

        var merged = ServiceMapMerge.Merge([a, b], Hour);

        var node = Assert.Single(merged.Nodes);
        Assert.Equal(new TrafficStats(150, 5, 500), node.Now);
        Assert.Equal("Kubernetes", node.Host);
        Assert.Equal(["ai-1", "ai-2"], node.Origins);
        Assert.Equal(new TrafficStats(75, 1, 30), Assert.Single(merged.Edges).Now);
    }

    [Fact]
    public void Layout_puts_callers_left_of_what_they_call()
    {
        var map = new ServiceMap([Node("web"), Node("orders"), Node("payments"), Node("db", ServiceKind.Database)],
            [Edge("web", "orders"), Edge("orders", "payments"), Edge("orders", "db"), Edge("payments", "db")], Hour);

        var layout = ServiceLayout.Compute(map);
        var rank = layout.Nodes.ToDictionary(n => n.Node.Id, n => n.Rank);

        Assert.Equal(0, rank["web"]);
        Assert.Equal(1, rank["orders"]);
        Assert.Equal(2, rank["payments"]);
        Assert.Equal(3, rank["db"]);
        Assert.All(layout.Edges, e => Assert.False(e.Backwards));
        Assert.True(layout.Width > 3 * ServiceLayout.NodeWidth);
    }

    [Fact]
    public void Layout_never_overlaps_nodes()
    {
        var nodes = Enumerable.Range(0, 6).Select(i => Node($"svc{i}")).Append(Node("hub")).ToList();
        var edges = nodes.Take(6).Select(n => Edge(n.Id, "hub")).ToList();

        var placed = ServiceLayout.Compute(new ServiceMap(nodes, edges, Hour)).Nodes;

        foreach (var a in placed)
        {
            foreach (var b in placed.Where(b => b != a))
                Assert.False(a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height, $"{a.Node.Id} overlaps {b.Node.Id}");
        }
    }

    [Fact]
    public void Cycles_are_drawn_with_one_backwards_edge()
    {
        var map = new ServiceMap([Node("a"), Node("b")], [Edge("a", "b"), Edge("b", "a")], Hour);

        var edges = ServiceLayout.Compute(map).Edges;

        Assert.Single(edges, e => e.Backwards);
        Assert.Single(edges, e => !e.Backwards);
    }

    [Fact]
    public void Edges_to_unknown_nodes_and_self_calls_are_left_out_of_the_drawing() =>
        Assert.Empty(ServiceLayout.Compute(new ServiceMap([Node("a")], [Edge("a", "missing"), Edge("a", "a")], Hour)).Edges);

    [Fact]
    public void Failing_and_silent_services_and_bad_calls_become_findings()
    {
        var map = new ServiceMap(
            [
                Node("orders", now: T(1000, 200)),
                Node("email", now: TrafficStats.None, before: T(50)),
                Node("web"),
                Node("db", ServiceKind.Database, now: TrafficStats.None, before: TrafficStats.None),
            ],
            [Edge("web", "orders", T(1000, 0, 3000), T(1000, 0, 200)), Edge("orders", "db")], Hour);

        var findings = ServicesCheck.Findings(map);

        Assert.Contains(findings, f => f.Title == "orders is failing" && f.Severity == Severity.Error);
        Assert.Contains(findings, f => f.Title == "email has gone silent" && f.Severity == Severity.Warning);
        Assert.Contains(findings, f => f.Title == "Calls from web to orders are degraded");
        Assert.Equal(3, findings.Count);
    }
}
