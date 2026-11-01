namespace OpsDashboard.Core.Model;

/// <summary>A cloud-neutral resource record. <see cref="Source"/> names where it came from (e.g. "Azure Resource Graph").</summary>
public sealed record CloudResource(
    string Provider,
    string Id,
    string Name,
    string Type,
    string? Location,
    string? ScopeId,
    string? Group,
    IReadOnlyDictionary<string, string> Tags,
    string Source)
{
    public string? EnvironmentName { get; init; }
}
