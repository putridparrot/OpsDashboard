using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace OpsDashboard.Shell.Layout;

/// <summary>
/// Plugins name their nav icon as text (the core doesn't reference Fluent UI), so it's looked up here among the
/// regular 20px icons.
/// </summary>
internal static class NavIcons
{
    public static Icon Resolve(string name)
    {
        var known = typeof(Icons.Regular.Size20.Home);
        var type = known.Assembly.GetType(known.FullName![..^nameof(Icons.Regular.Size20.Home).Length] + name);
        return type is not null && Activator.CreateInstance(type) is Icon icon ? icon : new Icons.Regular.Size20.Apps();
    }
}
