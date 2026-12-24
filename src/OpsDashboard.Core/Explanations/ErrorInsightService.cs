using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Explanations;

/// <summary>
/// A dependency's cloud resource: where it is, how it's reached, and its health now. Found by a provider's
/// <see cref="IDependencyLookup"/>.
/// </summary>
public sealed record DependencyResource(Dependency Dependency, string Provider, string Id, string Name, string Type)
{
    public string? Location { get; init; }

    /// <summary>The resource group, project or account it sits in, for display.</summary>
    public string? Container { get; init; }

    public string? ProvisioningState { get; init; }

    /// <summary>e.g. "Enabled" or "Disabled"; disabled means it can only be reached through a private endpoint.</summary>
    public string? PublicNetworkAccess { get; init; }

    public int PrivateEndpoints { get; init; }

    /// <summary>The provider's health for it right now (e.g. Available, Degraded, Unavailable), with its summary.</summary>
    public string? Health { get; init; }

    public string? HealthSummary { get; init; }
}

/// <summary>
/// Finds the cloud resources behind the dependencies named in an error. Read-only; returns nothing (rather than
/// throwing) when they can't be found or read.
/// </summary>
public interface IDependencyLookup
{
    string Provider { get; }

    Task<IReadOnlyList<DependencyResource>> FindAsync(
        IReadOnlyList<Dependency> dependencies, IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken);
}

/// <summary>Diagnoses error text with every provider's knowledge, and looks up the resources it names.</summary>
public sealed class ErrorInsightService(IEnumerable<IErrorKnowledge> knowledge, IEnumerable<IDependencyLookup> lookups)
{
    private readonly IReadOnlyList<IErrorKnowledge> _knowledge = knowledge.ToList();
    private readonly IReadOnlyList<IDependencyLookup> _lookups = lookups.ToList();

    public IReadOnlyList<IErrorKnowledge> Knowledge => _knowledge;

    public ErrorDiagnosis Diagnose(string? text) => ErrorWording.Diagnose(text, _knowledge);

    public ErrorDiagnosis? DiagnoseLines(IEnumerable<string> lines) => ErrorInsights.DiagnoseLines(lines, _knowledge);

    /// <inheritdoc cref="ErrorWording.ForFinding"/>
    public ErrorDiagnosis? ForFinding(Severity severity, string? detail) => ErrorWording.ForFinding(severity, detail, _knowledge);

    /// <summary>The resources behind the diagnosis's dependencies, from each provider that recognised one.</summary>
    public async Task<IReadOnlyList<DependencyResource>> FindResourcesAsync(
        ErrorDiagnosis diagnosis, IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var tasks = _lookups.Select(async lookup =>
        {
            var mine = diagnosis.Dependencies.Where(d => string.Equals(d.Provider, lookup.Provider, StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count == 0)
                return (IReadOnlyList<DependencyResource>)[];
            try
            {
                return await lookup.FindAsync(mine, environments, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return [];
            }
        });
        return (await Task.WhenAll(tasks)).SelectMany(r => r).ToList();
    }
}
