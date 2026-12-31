using Microsoft.Extensions.DependencyInjection;

namespace OpsDashboard.Core.Plugins;

/// <summary>
/// A plugin adds a cloud provider and/or a capability without touching the core. It contributes through
/// <see cref="ConfigureServices"/>, by registering any of:
/// <list type="bullet">
///   <item>provider capabilities (<c>ISignInProvider</c>, <c>IScopeDiscovery</c>, <c>IResourceInventoryProvider</c>…)</item>
///   <item>background checks (<c>IMonitorTask</c>)</item>
///   <item>root-cause rules (<c>IExplanationRule</c>)</item>
/// </list>
/// Routable Razor pages in the plugin assembly are picked up automatically; <see cref="NavItems"/> puts them in
/// the menu.
/// </summary>
public interface IOpsPlugin
{
    string Id { get; }

    string Name { get; }

    string Description { get; }

    /// <summary>Where the Plugins page lists it, and the menu group of its pages unless they name their own.</summary>
    string Group => PluginGroups.Other;

    IReadOnlyList<NavItem> NavItems { get; }

    /// <summary>What can be switched off by itself, without switching off the whole plugin.</summary>
    IReadOnlyList<PluginPart> Parts => [];

    void ConfigureServices(IServiceCollection services);
}

/// <param name="Icon">A Fluent UI icon name, e.g. "Server" (regular, 20px).</param>
public sealed record NavItem(string Title, string Href, string Icon, int Order = 100)
{
    /// <summary>The menu group it starts in; null means its plugin's <see cref="IOpsPlugin.Group"/>.</summary>
    public string? Group { get; init; }
}
