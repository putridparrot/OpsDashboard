using System.Reflection;
using System.Runtime.Loader;

namespace OpsDashboard.Core.Plugins;

public sealed record LoadedPlugin(string Id, string Name, string Description, Assembly? Assembly, IOpsPlugin? Plugin, bool Enabled)
{
    public string? LoadError { get; init; }
}

/// <summary>The plugins found at start-up. Switching one, or a part of one, on or off takes effect on restart.</summary>
public sealed class PluginCatalog(IReadOnlyList<LoadedPlugin> plugins, IReadOnlyCollection<string>? disabledParts = null)
{
    private readonly HashSet<string> _disabledParts = new(disabledParts ?? [], StringComparer.OrdinalIgnoreCase);

    public const string AssemblyPattern = "OpsDashboard.Plugins.*.dll";

    public IReadOnlyList<LoadedPlugin> All { get; } = plugins;

    public IEnumerable<IOpsPlugin> Enabled => All.Where(p => p is { Enabled: true, Plugin: not null }).Select(p => p.Plugin!);

    public IEnumerable<Assembly> EnabledAssemblies =>
        All.Where(p => p is { Enabled: true, Assembly: not null }).Select(p => p.Assembly!).Distinct();

    /// <summary>The menu pages of everything that's on, each with its group.</summary>
    public IEnumerable<NavItem> NavItems => Enabled
        .SelectMany(p =>
        {
            var off = DisabledParts(p).SelectMany(part => part.Pages).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return p.NavItems.Where(n => !off.Contains(n.Href)).Select(n => n with { Group = n.Group ?? p.Group });
        })
        .OrderBy(n => n.Order).ThenBy(n => n.Title);

    /// <summary>Whether a part was on at start-up.</summary>
    public bool IsPartOn(string pluginId, string partId) => !_disabledParts.Contains(PluginPart.KeyOf(pluginId, partId));

    /// <summary>The plugin is on, but the part of it that provides <paramref name="capability"/> was switched off.</summary>
    public bool IsSwitchedOff(string pluginId, Type capability) => Enabled
        .Where(p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase))
        .SelectMany(DisabledParts)
        .Any(p => p.Registers.Contains(capability));

    public IEnumerable<PluginPart> DisabledParts(IOpsPlugin plugin) => plugin.Parts.Where(p => !IsPartOn(plugin.Id, p.Id));

    /// <summary>Loads every <see cref="AssemblyPattern"/> file in <paramref name="directory"/> and creates its plugins.</summary>
    public static PluginCatalog Discover(string directory, IReadOnlyCollection<string> disabledIds, IReadOnlyCollection<string>? disabledParts = null)
    {
        var found = new List<LoadedPlugin>();
        foreach (var path in Directory.EnumerateFiles(directory, AssemblyPattern).Order())
        {
            Assembly assembly;
            try
            {
                var name = AssemblyName.GetAssemblyName(path);
                assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), name))
                    ?? AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
            }
            catch (Exception ex)
            {
                var file = Path.GetFileNameWithoutExtension(path);
                found.Add(new LoadedPlugin(file, file, "", null, null, false) { LoadError = ex.Message });
                continue;
            }

            foreach (var type in assembly.GetTypes().Where(t => typeof(IOpsPlugin).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false }))
            {
                try
                {
                    var plugin = (IOpsPlugin)Activator.CreateInstance(type)!;
                    var enabled = !disabledIds.Contains(plugin.Id, StringComparer.OrdinalIgnoreCase);
                    found.Add(new LoadedPlugin(plugin.Id, plugin.Name, plugin.Description, assembly, plugin, enabled));
                }
                catch (Exception ex)
                {
                    found.Add(new LoadedPlugin(type.FullName!, type.Name, "", assembly, null, false) { LoadError = ex.Message });
                }
            }
        }
        return new PluginCatalog(found, disabledParts);
    }
}
