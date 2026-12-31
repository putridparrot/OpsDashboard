using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Core.Tests;

public sealed class MenuLayoutTests
{
    private static readonly NavItem Status = new("Azure status", "azure/status", "X", 40) { Group = "Azure" };
    private static readonly NavItem Alerts = new("Azure alerts", "azure/alerts", "X", 41) { Group = "Azure" };
    private static readonly NavItem Issues = new("Issues", "issues", "X", 46) { Group = "Applications" };
    private static readonly NavItem Queues = new("Message queues", "messaging", "X", 50) { Group = "Platform" };
    private static readonly NavItem Files = new("Files", "blobs", "X", 54) { Group = "Platform" };
    private static readonly NavItem[] All = [Files, Queues, Issues, Alerts, Status];

    private readonly MenuSettings _menu = new();

    private static string Show(IEnumerable<MenuGroup> groups) => string.Join("; ", groups.Select(g => $"{g.Name}: {string.Join(", ", g.Pages.Select(p => p.Item.Href))}"));

    private string Shown(params NavItem[] items) => Show(MenuLayout.Visible(items.Length == 0 ? All : items, _menu));

    [Fact]
    public void Starts_with_the_plugins_own_groups_in_menu_order() =>
        Assert.Equal("Azure: azure/status, azure/alerts; Applications: issues; Platform: messaging, blobs", Shown());

    [Fact]
    public void Hidden_pages_leave_the_menu_but_stay_in_the_editor()
    {
        MenuLayout.SetHidden(_menu, "issues", true);
        MenuLayout.SetHidden(_menu, "messaging", true);

        Assert.Equal("Azure: azure/status, azure/alerts; Platform: blobs", Shown());
        Assert.True(MenuLayout.Build(All, _menu).Single(g => g.Name == "Applications").Pages.Single().Hidden);

        MenuLayout.SetHidden(_menu, "issues", false);
        Assert.Contains("issues", Shown());
    }

    [Fact]
    public void Pages_and_groups_move()
    {
        MenuLayout.MovePage(All, _menu, "blobs", -1);
        MenuLayout.MoveGroup(All, _menu, "Platform", -1);
        MenuLayout.MovePageTo(All, _menu, "messaging", "azure");

        Assert.Equal("Azure: azure/status, azure/alerts, messaging; Platform: blobs; Applications: issues", Shown());
    }

    [Fact]
    public void Moving_past_either_end_does_nothing()
    {
        MenuLayout.MovePage(All, _menu, "azure/status", -1);
        MenuLayout.MoveGroup(All, _menu, "Platform", 1);
        MenuLayout.MoveGroup(All, _menu, "missing", 1);

        Assert.Null(_menu.Groups);
    }

    [Fact]
    public void A_switched_off_plugins_pages_come_back_where_they_were()
    {
        MenuLayout.MovePageTo(All, _menu, "messaging", "Azure");
        MenuLayout.MovePageTo(All, _menu, "issues", "Azure");

        // Message queues off: one click still moves Issues past Azure alerts, not past the page you can't see.
        NavItem[] without = [Status, Alerts, Issues, Files];
        MenuLayout.MovePage(without, _menu, "issues", -1);
        Assert.Equal("Azure: azure/status, issues, azure/alerts; Platform: blobs", Shown(without));

        Assert.Contains("messaging", MenuLayout.Visible(All, _menu).Single(g => g.Name == "Azure").Pages.Select(p => p.Item.Href));
    }

    [Fact]
    public void A_group_whose_plugins_are_all_off_is_skipped()
    {
        MenuLayout.AddGroup(All, _menu, "Mine");
        NavItem[] without = [Status, Alerts, Queues, Files];
        Assert.DoesNotContain(MenuLayout.Build(without, _menu), g => g.Name == "Applications");

        MenuLayout.MoveGroup(without, _menu, "Platform", -1);

        Assert.Equal("Platform: messaging, blobs; Azure: azure/status, azure/alerts", Shown(without));
    }

    [Fact]
    public void A_new_page_joins_its_group_even_after_a_rename()
    {
        MenuLayout.RenameGroup([Status, Issues], _menu, "Azure", "My cloud");

        Assert.Equal("My cloud: azure/status, azure/alerts; Applications: issues; Platform: messaging, blobs", Shown());
    }

    [Fact]
    public void Group_names_are_unique_and_not_blank()
    {
        Assert.True(MenuLayout.AddGroup(All, _menu, " Mine "));
        Assert.False(MenuLayout.AddGroup(All, _menu, "mine"));
        Assert.False(MenuLayout.AddGroup(All, _menu, "  "));
        Assert.False(MenuLayout.RenameGroup(All, _menu, "Mine", "AZURE"));
        Assert.True(MenuLayout.RenameGroup(All, _menu, "azure", "AZURE"));
    }

    [Fact]
    public void A_folded_group_stays_folded_when_renamed()
    {
        MenuLayout.SetCollapsed(_menu, "Platform", true);
        MenuLayout.RenameGroup(All, _menu, "Platform", "Data");

        Assert.Equal(["Data"], _menu.Collapsed);
        Assert.True(MenuLayout.Visible(All, _menu).Single(g => g.Name == "Data").Collapsed);
    }

    [Theory]
    [InlineData("", "Azure: azure/status, azure/alerts; Applications: issues; Platform: messaging, blobs")]
    [InlineData("  ", "Azure: azure/status, azure/alerts; Applications: issues; Platform: messaging, blobs")]
    [InlineData("QUE", "Platform: messaging")]
    [InlineData("platform", "Platform: messaging, blobs")]
    [InlineData("alert az", "Azure: azure/alerts")]
    [InlineData("platform issues", "")]
    [InlineData("nothing", "")]
    public void The_filter_finds_pages_by_title_or_group(string filter, string shown) =>
        Assert.Equal(shown, Show(MenuLayout.Filter(MenuLayout.Visible(All, _menu), filter)));

    [Fact]
    public void The_filter_opens_folded_groups_but_leaves_hidden_pages_out()
    {
        MenuLayout.SetCollapsed(_menu, "Platform", true);
        MenuLayout.SetHidden(_menu, "blobs", true);

        var group = Assert.Single(MenuLayout.Filter(MenuLayout.Visible(All, _menu), "platform"));

        Assert.False(group.Collapsed);
        Assert.Equal("messaging", Assert.Single(group.Pages).Item.Href);
        Assert.Equal(["Platform"], _menu.Collapsed); // folded again once the filter is cleared
    }

    [Fact]
    public void Only_empty_groups_can_be_removed()
    {
        MenuLayout.AddGroup(All, _menu, "Mine");
        MenuLayout.RemoveEmptyGroup(All, _menu, "Mine");
        MenuLayout.RemoveEmptyGroup(All, _menu, "Azure");

        Assert.Equal(["Azure", "Applications", "Platform"], _menu.Groups!.Select(g => g.Name));
    }
}
