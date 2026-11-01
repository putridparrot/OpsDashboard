using System.Reflection;
using System.Runtime.Loader;

namespace OpsDashboard.Core.Plugins;

public sealed record LoadedPlugin(string Id, string Name, string Description, Assembly? Assembly, IOpsPlugin? Plugin, bool Enabled)
{
    public string? LoadError { get; init; }
}

/// <summary>The plugins found at start-up. Enabling or disabling one takes effect on restart.</summary>
public sealed class PluginCatalog(IReadOnlyList<LoadedPlugin> plugins)
{
    public const string AssemblyPattern = "OpsDashboard.Plugins.*.dll";

    public IReadOnlyList<LoadedPlugin> All { get; } = plugins;

    public IEnumerable<IOpsPlugin> Enabled => All.Where(p => p is { Enabled: true, Plugin: not null }).Select(p => p.Plugin!);

    public IEnumerable<Assembly> EnabledAssemblies =>
        All.Where(p => p is { Enabled: true, Assembly: not null }).Select(p => p.Assembly!).Distinct();

    public IEnumerable<NavItem> NavItems => Enabled.SelectMany(p => p.NavItems).OrderBy(n => n.Order).ThenBy(n => n.Title);

    /// <summary>Loads every <see cref="AssemblyPattern"/> file in <paramref name="directory"/> and creates its plugins.</summary>
    public static PluginCatalog Discover(string directory, IReadOnlyCollection<string> disabledIds)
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
        return new PluginCatalog(found);
    }
}
