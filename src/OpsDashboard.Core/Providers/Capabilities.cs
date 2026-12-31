using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Providers;

/// <summary>Well-known provider keys. Plugins may add others; the core never switches on these.</summary>
public static class ProviderNames
{
    public const string Azure = "azure";
    public const string Aws = "aws";
    public const string Gcp = "gcp";
    public const string Cloudflare = "cloudflare";
}

/// <summary>A capability result plus anything that couldn't be checked.</summary>
public sealed record ProviderResult<T>(T Value, IReadOnlyList<BlindSpot> BlindSpots)
{
    public bool Truncated { get; init; }

    /// <summary>Read-only commands that show the same data, for "see it yourself".</summary>
    public IReadOnlyList<string> Commands { get; init; } = [];
}

public sealed record SignInStatus(bool IsSignedIn, string Method, string? Account = null, string? Tenant = null)
{
    public Explanation? Problem { get; init; }
}

/// <summary>Uses the engineer's existing cloud login (CLI / SSO / ADC). Never stores credentials.</summary>
public interface ISignInProvider
{
    string Provider { get; }

    string DisplayName { get; }

    Task<SignInStatus> GetStatusAsync(CancellationToken cancellationToken);
}

/// <summary>Lists the scopes the signed-in identity can see, for setting up environments and checking access.</summary>
public interface IScopeDiscovery
{
    string Provider { get; }

    /// <summary>Top-level scopes when <paramref name="parent"/> is null, otherwise the parent's children.</summary>
    Task<IReadOnlyList<CloudScope>> ListScopesAsync(CloudScope? parent, CancellationToken cancellationToken);

    CloudScope? GetParent(CloudScope scope);

    /// <summary>The CLI command that shows this scope, for "see it yourself".</summary>
    string ShowScopeCommand(CloudScope scope);

    /// <summary>What its top-level scopes are called, in the plural, e.g. "subscriptions".</summary>
    string TopScopesName => "scopes";

    /// <summary>What can be picked inside one of them, e.g. "groups, clusters and telemetry"; null when there's nothing beneath.</summary>
    string? ChildScopesName => null;
}

public sealed record ResourceQuery(string? Text = null, string? Type = null, int MaxResults = 1000)
{
    /// <summary>Also read each resource's kind, SKU and configuration (more data, so only when needed).</summary>
    public bool IncludeDetails { get; init; }
}

/// <summary>
/// Optional, alongside <see cref="IScopeDiscovery"/>: finds scopes by name everywhere the sign-in can see, so you can
/// add a cluster or group without knowing which subscription or account it's in.
/// </summary>
public interface IScopeSearch
{
    /// <param name="text">Part of the name; empty finds everything of that kind.</param>
    /// <param name="kind">Only this kind of scope (e.g. <see cref="ScopeKinds.Telemetry"/>); null for all it can search.</param>
    Task<IReadOnlyList<CloudScope>> SearchScopesAsync(string text, string? kind, CancellationToken cancellationToken);
}

public interface IResourceInventoryProvider
{
    string Provider { get; }

    /// <summary>Shown next to each record, e.g. "Azure Resource Graph".</summary>
    string SourceName { get; }

    Task<ProviderResult<IReadOnlyList<CloudResource>>> ListResourcesAsync(
        IReadOnlyList<CloudScope> scopes, ResourceQuery query, CancellationToken cancellationToken);

    string DescribeCommand(IReadOnlyList<CloudScope> scopes, ResourceQuery query);

    /// <summary>The CLI command that shows one resource, for "see it yourself".</summary>
    string? ShowCommand(CloudResource resource) => null;
}
