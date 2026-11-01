using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Tests;

internal sealed class ManualTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

internal static class Fixtures
{
    public static readonly DateTimeOffset T0 = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    public static CloudScope Scope(string id, string provider = "fake", string kind = ScopeKinds.Subscription) => new(provider, kind, id, id);

    public static EnvironmentDefinition Env(string name, params CloudScope[] scopes) => new() { Name = name, Scopes = [.. scopes] };

    public static Explanation Why(string rule = "test.rule") => new(rule, "summary", "cause", ["check"], "cmd");
}

internal sealed class FakeSignIn(string provider, Func<SignInStatus> status) : ISignInProvider
{
    public string Provider => provider;

    public string DisplayName => provider.ToUpperInvariant();

    public Task<SignInStatus> GetStatusAsync(CancellationToken cancellationToken) => Task.FromResult(status());
}

internal sealed class FakeDiscovery(string provider, Func<CloudScope?, IReadOnlyList<CloudScope>> list) : IScopeDiscovery
{
    public string Provider => provider;

    public Task<IReadOnlyList<CloudScope>> ListScopesAsync(CloudScope? parent, CancellationToken cancellationToken) =>
        Task.FromResult(list(parent));

    public CloudScope? GetParent(CloudScope scope) =>
        scope.Kind == ScopeKinds.ResourceGroup ? Fixtures.Scope(scope.Id.Split('/')[0], provider) : null;

    public string ShowScopeCommand(CloudScope scope) => $"show {scope.Id}";
}

internal sealed class FakeInventory(string provider, Func<IReadOnlyList<CloudScope>, ProviderResult<IReadOnlyList<CloudResource>>> list) : IResourceInventoryProvider
{
    public string Provider => provider;

    public string SourceName => $"{provider} source";

    public Task<ProviderResult<IReadOnlyList<CloudResource>>> ListResourcesAsync(
        IReadOnlyList<CloudScope> scopes, ResourceQuery query, CancellationToken cancellationToken) =>
        Task.FromResult(list(scopes));

    public string DescribeCommand(IReadOnlyList<CloudScope> scopes, ResourceQuery query) => $"{provider} list";

    public static CloudResource Resource(string provider, string name) =>
        new(provider, $"/{name}", name, "type", "here", "scope", "group", new Dictionary<string, string>(), $"{provider} source");
}

/// <summary>Shaped like the Azure/AWS SDK exceptions: an int Status and a string ErrorCode.</summary>
internal sealed class SdkStyleException(int status, string errorCode, string message) : Exception(message)
{
    public int Status { get; } = status;

    public string ErrorCode { get; } = errorCode;
}
