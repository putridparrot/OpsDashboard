using Azure.ResourceManager;
using Azure.ResourceManager.Resources;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Subscriptions at the top level, resource groups beneath them.</summary>
public sealed class AzureScopeDiscovery(ArmClient arm) : IScopeDiscovery
{
    public string Provider => ProviderNames.Azure;

    public async Task<IReadOnlyList<CloudScope>> ListScopesAsync(CloudScope? parent, CancellationToken cancellationToken)
    {
        var scopes = new List<CloudScope>();
        if (parent is null)
        {
            await foreach (var sub in arm.GetSubscriptions().GetAllAsync(cancellationToken))
                scopes.Add(AzureScopes.Subscription(sub.Data.SubscriptionId, sub.Data.DisplayName));
            return scopes.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        if (parent.Kind != ScopeKinds.Subscription)
            return scopes;

        var subscription = arm.GetSubscriptionResource(SubscriptionResource.CreateResourceIdentifier(parent.Id));
        await foreach (var group in subscription.GetResourceGroups().GetAllAsync(cancellationToken: cancellationToken))
            scopes.Add(new CloudScope(ProviderNames.Azure, ScopeKinds.ResourceGroup, group.Id.ToString(), group.Data.Name));
        return scopes.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public CloudScope? GetParent(CloudScope scope) =>
        AzureScopes.SubscriptionIdOf(scope) is { } subscriptionId && scope.Kind == ScopeKinds.ResourceGroup
            ? AzureScopes.Subscription(subscriptionId)
            : null;

    public string ShowScopeCommand(CloudScope scope) => scope.Kind switch
    {
        ScopeKinds.ResourceGroup when AzureScopes.ResourceGroupNameOf(scope) is { } name =>
            $"az group show --subscription {AzureScopes.SubscriptionIdOf(scope)} --name {name}",
        _ => $"az account show --subscription {scope.Id}",
    };
}

/// <summary>
/// How Azure scopes are stored: a subscription's id is its GUID; a resource group's id is its ARM id,
/// <c>/subscriptions/{guid}/resourceGroups/{name}</c>.
/// </summary>
public static class AzureScopes
{
    public static CloudScope Subscription(string subscriptionId, string? displayName = null) =>
        new(ProviderNames.Azure, ScopeKinds.Subscription, subscriptionId, displayName);

    public static CloudScope ResourceGroup(string subscriptionId, string name) =>
        new(ProviderNames.Azure, ScopeKinds.ResourceGroup, $"/subscriptions/{subscriptionId}/resourceGroups/{name}", name);

    public static string? SubscriptionIdOf(CloudScope scope) => scope.Kind switch
    {
        ScopeKinds.Subscription => scope.Id,
        ScopeKinds.ResourceGroup => Segment(scope.Id, "subscriptions"),
        _ => null,
    };

    public static string? ResourceGroupNameOf(CloudScope scope) =>
        scope.Kind == ScopeKinds.ResourceGroup ? Segment(scope.Id, "resourceGroups") : null;

    private static string? Segment(string armId, string name)
    {
        var parts = armId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.FindIndex(parts, p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < parts.Length ? parts[index + 1] : null;
    }
}
