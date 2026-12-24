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

    /// <summary>The provider's sub-type, e.g. "functionapp,linux" for an App Service.</summary>
    public string? Kind { get; init; }

    /// <summary>Its size or tier. Only read when the query asks for details.</summary>
    public string? Sku { get; init; }

    /// <summary>Its configuration as path → value, secrets hidden (see ResourceProperties). Only read when the query asks for details.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();
}
