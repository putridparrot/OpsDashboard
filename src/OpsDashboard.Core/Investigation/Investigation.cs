using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Investigation;

/// <summary>What is being investigated: the time span of an operation and where it ran.</summary>
/// <param name="Services">Service names, as telemetry reports them (e.g. App Insights <c>cloud_RoleName</c>).</param>
/// <param name="Instances">Instances that served it (e.g. <c>cloud_RoleInstance</c>; the pod name on Kubernetes).</param>
public sealed record InvestigationScope(
    IReadOnlyList<EnvironmentDefinition> Environments,
    DateTimeOffset From,
    DateTimeOffset To,
    IReadOnlyList<string> Services,
    IReadOnlyList<string> Instances);

public sealed record InvestigationEvidence(Severity Severity, string Title)
{
    public string? Detail { get; init; }

    /// <summary>Who found it, e.g. "Kubernetes".</summary>
    public string? Source { get; init; }

    /// <summary>In-app link to see more.</summary>
    public string? Href { get; init; }

    /// <summary>External link, e.g. the provider's portal.</summary>
    public string? Url { get; init; }

    public DateTimeOffset? At { get; init; }
}

/// <summary>
/// Implemented by plugins that can add evidence to an investigation of one operation, e.g. the Kubernetes plugin
/// reporting that the pod that served the request was OOMKilled moments later. Read-only.
/// </summary>
public interface IInvestigationContributor
{
    string Name { get; }

    Task<IReadOnlyList<InvestigationEvidence>> GetEvidenceAsync(InvestigationScope scope, CancellationToken cancellationToken);
}
