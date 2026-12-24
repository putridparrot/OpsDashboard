using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Digest;

/// <summary>What the digest covers: these environments, since this time.</summary>
public sealed record DigestScope(IReadOnlyList<EnvironmentDefinition> Environments, DateTimeOffset Since);

/// <summary>One section of the daily digest, e.g. deployments or new issues.</summary>
public sealed record DigestSection(string Title, string Icon)
{
    /// <summary>One line, e.g. "4 deployments, 1 degraded".</summary>
    public string Summary { get; init; } = "";

    /// <summary>Something here needs looking at (shown first and highlighted).</summary>
    public bool NeedsAttention { get; init; }

    /// <summary>In-app page with the full picture.</summary>
    public string? Href { get; init; }

    public IReadOnlyList<DigestItem> Items { get; init; } = [];
}

public sealed record DigestItem(Severity Severity, string Title)
{
    public string? Detail { get; init; }

    public string? Href { get; init; }

    public string? EnvironmentName { get; init; }

    public DateTimeOffset? At { get; init; }
}

/// <summary>
/// Implemented by plugins that add a section to the daily digest ("what happened since yesterday"), e.g.
/// deployments, new issues or Kubernetes problems.
/// </summary>
public interface IDigestContributor
{
    /// <summary>Position in the digest; lower comes first.</summary>
    int Order { get; }

    /// <summary>The section, or null when the plugin has nothing to say (e.g. not configured).</summary>
    Task<DigestSection?> GetSectionAsync(DigestScope scope, CancellationToken cancellationToken);
}
