using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class EnvironmentDefinitionTests
{
    [Fact]
    public void Settings_for_some_providers_show_when_a_scope_is_theirs_or_there_are_none_yet()
    {
        Assert.True(Env("new").MayUse(["azure"]));
        Assert.True(Env("prod", Scope("s1", "Azure"), Scope("c1", "kubeconfig")).MayUse(["azure"]));
        Assert.False(Env("eks", Scope("c1", "kubeconfig")).MayUse(["azure"]));
        Assert.False(Env("prod", Scope("s1", "azure")).MayUse([]));
    }
}
