using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

public sealed class RefusalMemoryTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_refused_call_is_skipped_for_a_while_then_asked_again()
    {
        var clock = new Clock();
        var memory = new RefusalMemory(clock);
        var refusal = new InvalidOperationException("403");

        memory.Remember("aks:dev", "pods", RefusalMemory.ClusterWide, refusal);

        Assert.Same(refusal, memory.Known("aks:dev", "pods", RefusalMemory.ClusterWide));
        Assert.Null(memory.Known("aks:dev", "pods", "shop"));
        Assert.Null(memory.Known("aks:prod", "pods", RefusalMemory.ClusterWide));

        clock.Now += RefusalMemory.KeepFor;

        Assert.Null(memory.Known("aks:dev", "pods", RefusalMemory.ClusterWide));
    }

    [Fact]
    public void Signing_in_again_forgets_a_clusters_refusals_only()
    {
        var memory = new RefusalMemory(new Clock());
        memory.Remember("aks:dev", "nodes", RefusalMemory.ClusterWide, new Exception());
        memory.Remember("aks:prod", "nodes", RefusalMemory.ClusterWide, new Exception());

        memory.Forget("aks:dev");

        Assert.Null(memory.Known("aks:dev", "nodes", RefusalMemory.ClusterWide));
        Assert.NotNull(memory.Known("aks:prod", "nodes", RefusalMemory.ClusterWide));
    }
}
