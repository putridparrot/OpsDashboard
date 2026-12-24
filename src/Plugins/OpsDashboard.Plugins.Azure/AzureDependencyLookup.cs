using System.Text.Json;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Finds the Azure resources behind the dependencies named in an error, by name and type with Resource Graph across
/// every environment's subscriptions (a shared cache or database often lives in another one), with their network
/// access and Resource Health. Read-only; returns nothing (rather than an error) when they can't be found or read.
/// </summary>
public sealed class AzureDependencyLookup(ResourceGraphClient graph) : IDependencyLookup
{
    public string Provider => ProviderNames.Azure;

    public async Task<IReadOnlyList<DependencyResource>> FindAsync(
        IReadOnlyList<Dependency> dependencies, IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var azure = dependencies.Where(d => d.ResourceType is not null && d.ResourceName is not null).ToList();
        var subscriptions = ResourceGraph.SubscriptionIds(environments.SelectMany(e => e.ScopesFor(ProviderNames.Azure)).ToList());
        if (azure.Count == 0 || subscriptions.Count == 0)
            return [];
        try
        {
            var (pages, _, _) = await graph.QueryAsync(DependencyGraph.ResourcesQuery(azure), subscriptions, 100, cancellationToken);
            var found = pages.SelectMany(p => DependencyGraph.ParseResources(p, azure)).ToList();
            if (found.Count == 0)
                return found;

            var (healthPages, _, _) = await graph.QueryAsync(DependencyGraph.HealthQuery(found.Select(f => f.Id)), subscriptions, 100, cancellationToken);
            return DependencyGraph.WithHealth(found, healthPages.SelectMany(DependencyGraph.ParseHealth).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }
}

/// <summary>The Resource Graph queries behind <see cref="AzureDependencyLookup"/>. Pure, so it's unit tested.</summary>
internal static class DependencyGraph
{
    public static string ResourcesQuery(IReadOnlyList<Dependency> dependencies) => $"""
        resources
        | where type in~ ({string.Join(", ", dependencies.Select(d => ResourceGraph.Literal(d.ResourceType!)).Distinct())})
            and name in~ ({string.Join(", ", dependencies.Select(d => ResourceGraph.Literal(d.ResourceName!)).Distinct())})
        | project id, name, type, resourceGroup, location, provisioning = tostring(properties.provisioningState),
                  publicAccess = tostring(properties.publicNetworkAccess), privateEndpoints = array_length(properties.privateEndpointConnections)
        """.Replace("\r", "");

    public static string HealthQuery(IEnumerable<string> resourceIds) => $"""
        healthresources
        | where type =~ 'microsoft.resourcehealth/availabilitystatuses'
        | extend target = tolower(coalesce(tostring(properties.targetResourceId), substring(id, 0, indexof(tolower(id), '/providers/microsoft.resourcehealth'))))
        | where target in ({string.Join(", ", resourceIds.Select(id => ResourceGraph.Literal(id.ToLowerInvariant())))})
        | project target, state = tostring(properties.availabilityState), summary = tostring(properties.summary)
        """.Replace("\r", "");

    public static IEnumerable<DependencyResource> ParseResources(string json, IReadOnlyList<Dependency> dependencies)
    {
        using var doc = JsonDocument.Parse(json);
        var found = new List<DependencyResource>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var name = Str(row, "name");
            var type = Str(row, "type");
            var dependency = dependencies.FirstOrDefault(d =>
                d.ResourceName!.Equals(name, StringComparison.OrdinalIgnoreCase) && d.ResourceType!.Equals(type, StringComparison.OrdinalIgnoreCase));
            if (dependency is null)
                continue;
            found.Add(new DependencyResource(dependency, ProviderNames.Azure, Str(row, "id"), name, type)
            {
                Container = Str(row, "resourceGroup"),
                Location = Str(row, "location"),
                ProvisioningState = Str(row, "provisioning"),
                PublicNetworkAccess = Str(row, "publicAccess"),
                PrivateEndpoints = row.TryGetProperty("privateEndpoints", out var pe) && pe.TryGetInt32(out var n) ? n : 0,
            });
        }
        return found;
    }

    public static IEnumerable<(string Target, string State, string Summary)> ParseHealth(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().Select(r => (Str(r, "target"), Str(r, "state"), Str(r, "summary"))).ToList();
    }

    public static IReadOnlyList<DependencyResource> WithHealth(IReadOnlyList<DependencyResource> found, IReadOnlyList<(string Target, string State, string Summary)> health) =>
        found.Select(f => health.FirstOrDefault(h => h.Target == f.Id.ToLowerInvariant()) is { State.Length: > 0 } h
            ? f with { Health = h.State, HealthSummary = h.Summary }
            : f).ToList();

    private static string Str(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";
}
