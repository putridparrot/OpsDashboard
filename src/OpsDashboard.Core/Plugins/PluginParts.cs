using Microsoft.Extensions.DependencyInjection;

namespace OpsDashboard.Core.Plugins;

/// <summary>
/// A part of a plugin that can be switched off by itself, e.g. Azure's message queues. While it's off, the services it names
/// aren't registered and its pages aren't in the menu, so nothing is read and nothing is checked for it.
/// </summary>
/// <param name="Id">Stable within the plugin, saved with the settings.</param>
public sealed record PluginPart(string Id, string Name, string Description)
{
    /// <summary>
    /// What it registers: the service type (a provider interface only this part registers) or the implementation type (one of
    /// several checks). Leave out anything the rest of the plugin asks for by its own type.
    /// </summary>
    public IReadOnlyList<Type> Registers { get; init; } = [];

    /// <summary>Hrefs of its menu pages.</summary>
    public IReadOnlyList<string> Pages { get; init; } = [];

    /// <summary>How a part is named in <c>AppSettings.DisabledParts</c>.</summary>
    public static string KeyOf(string pluginId, string partId) => $"{pluginId}/{partId}";

    /// <summary>Takes back what this part registered at or after <paramref name="from"/>, i.e. by its own plugin.</summary>
    public void RemoveFrom(IServiceCollection services, int from)
    {
        for (var i = services.Count - 1; i >= from; i--)
        {
            if (Registers.Contains(services[i].ServiceType) || (services[i].ImplementationType is { } type && Registers.Contains(type)))
                services.RemoveAt(i);
        }
    }
}

/// <summary>The groups the Plugins page and the menu start with. A plugin can also name its own.</summary>
public static class PluginGroups
{
    public const string Clouds = "Clouds";
    public const string Applications = "Applications";
    public const string Platform = "Platform";
    public const string Planning = "Changes and planning";
    public const string Numbers = "Signals and queries";
    public const string Other = "Other";

    /// <summary>The Plugins page's order; groups it doesn't name come after these.</summary>
    public static IReadOnlyList<string> Order { get; } = [Clouds, Applications, Platform, Planning, Numbers];
}
