using System.Text;
using System.Text.Json;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Builds Resource Graph (KQL) queries and reads their rows. Pure, so it's unit tested.</summary>
internal static class ResourceGraph
{
    public const string SourceName = "Azure Resource Graph";

    public static IReadOnlyList<string> SubscriptionIds(IReadOnlyList<CloudScope> scopes) =>
        scopes.Select(AzureScopes.SubscriptionIdOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static string BuildQuery(IReadOnlyList<CloudScope> scopes, ResourceQuery query)
    {
        var kql = new StringBuilder("Resources");
        kql.Append("\n| where ").Append(ScopeFilter(scopes));

        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            var text = Literal(query.Text.Trim());
            kql.Append($"\n| where name contains {text} or type contains {text} or resourceGroup contains {text}");
        }

        if (!string.IsNullOrWhiteSpace(query.Type))
            kql.Append($"\n| where type =~ {Literal(query.Type.Trim())}");

        kql.Append("\n| project id, name, type, location, resourceGroup, subscriptionId, tags");
        if (query.IncludeDetails)
            kql.Append(", kind, sku, properties");
        kql.Append("\n| order by name asc");
        return kql.ToString();
    }

    public const string ClusterType = "microsoft.containerservice/managedclusters";

    /// <summary>
    /// AKS clusters in the scopes, with what's needed to decide how (and whether) to connect. If the scopes name
    /// clusters, just those.
    /// </summary>
    public static string BuildClusterQuery(IReadOnlyList<CloudScope> scopes) =>
        $"""
        Resources
        | where type =~ '{ClusterType}'
        | where {(AzureScopes.Clusters(scopes) is { Count: > 0 } chosen ? $"id in~ ({string.Join(", ", chosen.Select(c => Literal(c.Id)))})" : ScopeFilter(scopes))}
        | project id, name, location, resourceGroup, subscriptionId,
            version = tostring(properties.currentKubernetesVersion),
            fqdn = tostring(properties.fqdn),
            privateFqdn = tostring(properties.privateFQDN),
            entraManaged = tobool(properties.aadProfile.managed),
            azureRbac = tobool(properties.aadProfile.enableAzureRBAC),
            localAccountsDisabled = tobool(properties.disableLocalAccounts),
            powerState = tostring(properties.powerState.code),
            monitoring = tobool(properties.addonProfiles.omsagent.enabled) == true or tobool(properties.addonProfiles.omsAgent.enabled) == true
                or tobool(properties.azureMonitorProfile.containerInsights.enabled) == true
        | order by name asc
        """.Replace("\r", "");

    /// <summary>A KQL predicate matching resources in any of the scopes ("false" if there are none).</summary>
    public static string ScopeFilter(IReadOnlyList<CloudScope> scopes)
    {
        var filters = scopes
            .Select(s => s.Kind switch
            {
                ScopeKinds.Subscription => $"subscriptionId =~ {Literal(s.Id)}",
                ScopeKinds.ResourceGroup when AzureScopes.SubscriptionIdOf(s) is { } sub && AzureScopes.ResourceGroupNameOf(s) is { } rg =>
                    $"(subscriptionId =~ {Literal(sub)} and resourceGroup =~ {Literal(rg)})",
                _ => null,
            })
            .OfType<string>()
            .Distinct()
            .ToList();
        return filters.Count == 0 ? "false" : string.Join(" or ", filters);
    }

    /// <summary>The same query from the Azure CLI (needs the resource-graph extension).</summary>
    public static string Command(IReadOnlyList<CloudScope> scopes, ResourceQuery query)
    {
        var kql = BuildQuery(scopes, query).Replace("\n", " ").Replace("\"", "\\\"");
        return $"az graph query -q \"{kql}\" --subscriptions {string.Join(' ', SubscriptionIds(scopes))} --first {Math.Min(query.MaxResults, 1000)}";
    }

    /// <summary>A KQL single-quoted string literal.</summary>
    public static string Literal(string value) =>
        "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    public static IReadOnlyList<CloudResource> ParseRows(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var resources = new List<CloudResource>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (row.TryGetProperty("tags", out var tagsElement) && tagsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var tag in tagsElement.EnumerateObject())
                    tags[tag.Name] = tag.Value.ValueKind == JsonValueKind.String ? tag.Value.GetString()! : tag.Value.GetRawText();
            }

            resources.Add(new CloudResource(
                ProviderNames.Azure,
                String(row, "id") ?? "",
                String(row, "name") ?? "",
                String(row, "type") ?? "",
                String(row, "location"),
                String(row, "subscriptionId"),
                String(row, "resourceGroup"),
                tags,
                SourceName)
            {
                Kind = String(row, "kind") is { Length: > 0 } kind ? kind : null,
                Sku = Sku(row),
                Properties = row.TryGetProperty("properties", out var properties) ? Core.Snapshots.ResourceProperties.Flatten(properties) : new Dictionary<string, string>(),
            });
        }
        return resources;
    }

    public static IReadOnlyList<KubernetesCluster> ParseClusters(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var clusters = new List<KubernetesCluster>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var name = String(row, "name") ?? "";
            var group = String(row, "resourceGroup") ?? "";
            var subscription = String(row, "subscriptionId") ?? "";
            var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in new[] { "fqdn", "privateFqdn", "powerState" })
            {
                if (String(row, key) is { Length: > 0 } value)
                    properties[key] = value;
            }
            foreach (var key in new[] { "entraManaged", "azureRbac", "localAccountsDisabled" })
                properties[key] = Flag(row, key) ? "true" : "false";

            clusters.Add(new KubernetesCluster(ProviderNames.Azure, String(row, "id") ?? "", name, "Azure Kubernetes Service")
            {
                Location = String(row, "location"),
                Version = String(row, "version"),
                Context = name,
                GetCredentialsCommand =
                    $"az aks get-credentials --subscription {subscription} -g {group} -n {name} && kubelogin convert-kubeconfig -l azurecli",
                Properties = properties,
                MonitoringSource = row.TryGetProperty("monitoring", out var on) && on.ValueKind == JsonValueKind.True ? "Container Insights" : null,
                ApiSupported = properties["entraManaged"] == "true",
                Stopped = properties.GetValueOrDefault("powerState") == "Stopped",
            });
        }
        return clusters;
    }

    /// <summary>Subscriptions asked for that the signed-in identity can't see.</summary>
    public static IReadOnlyList<string> Inaccessible(IReadOnlyList<string> requested, IEnumerable<string> accessible)
    {
        var visible = accessible.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return requested.Where(id => !visible.Contains(id)).ToList();
    }

    private static string? Sku(JsonElement row)
    {
        if (!row.TryGetProperty("sku", out var sku) || sku.ValueKind != JsonValueKind.Object)
            return null;
        var parts = new[] { "name", "tier", "capacity" }
            .Select(n => sku.TryGetProperty(n, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? v.ToString() : "")
            .Where(v => v.Length > 0).Distinct();
        return string.Join(" / ", parts) is { Length: > 0 } text ? text : null;
    }

    private static string? String(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A <c>tobool()</c> column: Resource Graph sends these as 1/0, not JSON true/false.</summary>
    internal static bool Flag(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => value.TryGetInt64(out var n) && n != 0,
            JsonValueKind.String => value.GetString() is "true" or "True" or "1",
            _ => false,
        };
}
