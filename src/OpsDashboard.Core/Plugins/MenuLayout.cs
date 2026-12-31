namespace OpsDashboard.Core.Plugins;

/// <summary>How the user arranged the plugins' pages in the menu. Kept with the settings, so it's exported with them.</summary>
public sealed class MenuSettings
{
    /// <summary>Groups in order, each with its pages in order; null until first changed, meaning the plugins' own groups.</summary>
    public List<MenuGroupSettings>? Groups { get; set; }

    /// <summary>Hrefs left out of the menu. Their checks still run; switch off the plugin, or its part, to stop those.</summary>
    public List<string> Hidden { get; set; } = [];

    /// <summary>Names of the groups that are folded.</summary>
    public List<string> Collapsed { get; set; } = [];
}

public sealed class MenuGroupSettings
{
    public string Name { get; set; } = "";

    /// <summary>Hrefs. Those of plugins that are off are kept, so pages come back where they were.</summary>
    public List<string> Pages { get; set; } = [];
}

public sealed record MenuPage(NavItem Item, bool Hidden);

public sealed record MenuGroup(string Name, IReadOnlyList<MenuPage> Pages, bool Collapsed);

/// <summary>Arranges the plugins' pages into the menu's groups. Pure apart from changing the settings it's given, so it's unit tested.</summary>
public static class MenuLayout
{
    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

    /// <summary>Every group with the pages available now, hidden ones included. Groups left empty by plugins that are off are left out.</summary>
    public static IReadOnlyList<MenuGroup> Build(IEnumerable<NavItem> items, MenuSettings settings)
    {
        var all = items.ToList();
        var byHref = all.GroupBy(i => i.Href, Same).ToDictionary(g => g.Key, g => g.First(), Same);
        return Arrange(all, settings)
            .Select(g => (Group: g, Pages: g.Pages.Where(byHref.ContainsKey).Select(h => new MenuPage(byHref[h], settings.Hidden.Contains(h, Same))).ToList()))
            .Where(g => g.Pages.Count > 0 || g.Group.Pages.Count == 0)
            .Select(g => new MenuGroup(g.Group.Name, g.Pages, settings.Collapsed.Contains(g.Group.Name, Same)))
            .ToList();
    }

    /// <summary>What the menu shows: no hidden pages, no empty groups.</summary>
    public static IReadOnlyList<MenuGroup> Visible(IEnumerable<NavItem> items, MenuSettings settings) =>
        Build(items, settings).Select(g => g with { Pages = g.Pages.Where(p => !p.Hidden).ToList() }).Where(g => g.Pages.Count > 0).ToList();

    /// <summary>Every word typed is in one of the texts, in any order.</summary>
    public static bool Matches(string filter, params string[] texts) =>
        filter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(w => texts.Any(t => t.Contains(w, StringComparison.CurrentCultureIgnoreCase)));

    /// <summary>Only the pages that match, by title or group name. Their groups are unfolded: a match has to be seen.</summary>
    public static IReadOnlyList<MenuGroup> Filter(IReadOnlyList<MenuGroup> groups, string filter) =>
        string.IsNullOrWhiteSpace(filter) ? groups
            : groups.Select(g => g with { Collapsed = false, Pages = g.Pages.Where(p => Matches(filter, p.Item.Title, g.Name)).ToList() })
                .Where(g => g.Pages.Count > 0).ToList();

    public static void SetHidden(MenuSettings settings, string href, bool hidden) => Set(settings.Hidden, href, hidden);

    public static void SetCollapsed(MenuSettings settings, string group, bool collapsed) => Set(settings.Collapsed, group, collapsed);

    /// <summary>Moves a page up (-1) or down (+1) within its group.</summary>
    public static void MovePage(IEnumerable<NavItem> items, MenuSettings settings, string href, int by)
    {
        var all = items.ToList();
        var groups = Arrange(all, settings);
        if (groups.FirstOrDefault(g => g.Pages.Contains(href, Same)) is not { } group)
            return;
        var shown = all.Select(i => i.Href).ToHashSet(Same);
        if (Swap(group.Pages, group.Pages.FindIndex(p => Same.Equals(p, href)), by, shown.Contains))
            settings.Groups = groups;
    }

    /// <summary>Puts a page at the end of another group.</summary>
    public static void MovePageTo(IEnumerable<NavItem> items, MenuSettings settings, string href, string groupName)
    {
        var groups = Arrange(items, settings);
        if (Find(groups, groupName) is not { } target || target.Pages.Contains(href, Same))
            return;
        foreach (var group in groups)
            group.Pages.RemoveAll(p => Same.Equals(p, href));
        target.Pages.Add(href);
        settings.Groups = groups;
    }

    /// <summary>Moves a group up (-1) or down (+1), past any group that isn't shown.</summary>
    public static void MoveGroup(IEnumerable<NavItem> items, MenuSettings settings, string name, int by)
    {
        var all = items.ToList();
        var shown = Build(all, settings).Select(g => g.Name).ToHashSet(Same);
        var groups = Arrange(all, settings);
        if (Swap(groups, groups.FindIndex(g => Same.Equals(g.Name, name)), by, g => shown.Contains(g.Name)))
            settings.Groups = groups;
    }

    /// <summary>Adds an empty group at the end. False if the name is blank or taken.</summary>
    public static bool AddGroup(IEnumerable<NavItem> items, MenuSettings settings, string name)
    {
        var groups = Arrange(items, settings);
        if (string.IsNullOrWhiteSpace(name) || Find(groups, name.Trim()) is not null)
            return false;
        groups.Add(new MenuGroupSettings { Name = name.Trim() });
        settings.Groups = groups;
        return true;
    }

    /// <summary>False if the new name is blank or another group has it.</summary>
    public static bool RenameGroup(IEnumerable<NavItem> items, MenuSettings settings, string from, string to)
    {
        var groups = Arrange(items, settings);
        to = to.Trim();
        if (to.Length == 0 || Find(groups, from) is not { } group || (Find(groups, to) is { } taken && taken != group))
            return false;
        if (settings.Collapsed.Contains(from, Same))
        {
            Set(settings.Collapsed, from, false);
            Set(settings.Collapsed, to, true);
        }
        group.Name = to;
        settings.Groups = groups;
        return true;
    }

    /// <summary>Removes a group that has no pages.</summary>
    public static void RemoveEmptyGroup(IEnumerable<NavItem> items, MenuSettings settings, string name)
    {
        var groups = Arrange(items, settings);
        if (groups.RemoveAll(g => Same.Equals(g.Name, name) && g.Pages.Count == 0) == 0)
            return;
        Set(settings.Collapsed, name, false);
        settings.Groups = groups;
    }

    /// <summary>
    /// The saved groups, plus pages they don't mention (a new plugin's): each goes to the group of its own name, else to one
    /// that already holds a page of the same default group (it was renamed or merged), else to a new one.
    /// </summary>
    private static List<MenuGroupSettings> Arrange(IEnumerable<NavItem> items, MenuSettings settings)
    {
        var all = items.OrderBy(i => i.Order).ThenBy(i => i.Title, StringComparer.Ordinal).ToList();
        var groups = (settings.Groups ?? []).Select(g => new MenuGroupSettings { Name = g.Name, Pages = [.. g.Pages] }).ToList();
        var placed = groups.SelectMany(g => g.Pages).ToHashSet(Same);
        var home = all.ToLookup(GroupOf, i => i.Href, Same);

        foreach (var item in all.Where(i => placed.Add(i.Href)))
        {
            var name = GroupOf(item);
            var group = Find(groups, name) ?? groups.FirstOrDefault(g => g.Pages.Any(p => home[name].Contains(p, Same)));
            if (group is null)
                groups.Add(group = new MenuGroupSettings { Name = name });
            group.Pages.Add(item.Href);
        }
        return groups;
    }

    private static string GroupOf(NavItem item) => item.Group ?? PluginGroups.Other;

    private static MenuGroupSettings? Find(List<MenuGroupSettings> groups, string name) => groups.FirstOrDefault(g => Same.Equals(g.Name, name));

    /// <summary>Swaps with the next one in that direction that's shown, so every click visibly moves it.</summary>
    private static bool Swap<T>(List<T> list, int at, int by, Func<T, bool> shown)
    {
        if (at < 0)
            return false;
        var to = at + by;
        while (to >= 0 && to < list.Count && !shown(list[to]))
            to += by;
        if (to < 0 || to >= list.Count)
            return false;
        (list[at], list[to]) = (list[to], list[at]);
        return true;
    }

    private static void Set(List<string> list, string value, bool on)
    {
        list.RemoveAll(v => Same.Equals(v, value));
        if (on)
            list.Add(value);
    }
}
