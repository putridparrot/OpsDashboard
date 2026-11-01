namespace OpsDashboard.Core.Model;

/// <summary>A named environment (dev, test, prod…) and the cloud scopes it maps to.</summary>
public sealed class EnvironmentDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public List<CloudScope> Scopes { get; set; } = [];

    public IEnumerable<string> Providers =>
        Scopes.Select(s => s.Provider).Distinct(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<CloudScope> ScopesFor(string provider) =>
        Scopes.Where(s => string.Equals(s.Provider, provider, StringComparison.OrdinalIgnoreCase)).ToList();
}
