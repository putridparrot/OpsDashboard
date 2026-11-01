namespace OpsDashboard.Core.Model;

/// <summary>
/// A piece of cloud an environment covers: an Azure subscription or resource group, an AWS account + region,
/// a GCP project. <see cref="Kind"/> and <see cref="Id"/> are interpreted by the provider plugin.
/// </summary>
public sealed record CloudScope(string Provider, string Kind, string Id, string? DisplayName = null)
{
    public string Label => string.IsNullOrWhiteSpace(DisplayName) ? Id : $"{DisplayName} ({Id})";

    public bool SameAs(CloudScope other) =>
        string.Equals(Provider, other.Provider, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Kind, other.Kind, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);
}

public static class ScopeKinds
{
    public const string Subscription = "subscription";
    public const string ResourceGroup = "resourceGroup";
}
