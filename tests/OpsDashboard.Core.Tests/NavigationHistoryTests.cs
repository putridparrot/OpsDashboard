using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Core.Tests;

public class NavigationHistoryTests
{
    private static NavigationHistory With(params string[] urls)
    {
        var history = new NavigationHistory();
        foreach (var url in urls)
            history.Visited(url, linkClicked: true);
        return history;
    }

    [Fact]
    public void Back_then_forward_returns_to_each_step()
    {
        var history = With("/", "/findings");

        Assert.Equal("/", history.Back());
        history.Visited("/", false); // the navigation Back asked for
        Assert.Equal((false, true), (history.CanGoBack, history.CanGoForward));

        Assert.Equal("/findings", history.Forward());
        history.Visited("/findings", false);
        Assert.Equal((true, false), (history.CanGoBack, history.CanGoForward));
    }

    [Fact]
    public void There_is_nowhere_to_go_at_the_start()
    {
        Assert.Null(new NavigationHistory().Back());
        Assert.Equal((false, false), (new NavigationHistory().CanGoBack, new NavigationHistory().CanGoForward));
        var history = With("/");
        Assert.Null(history.Back());
        Assert.Null(history.Forward());
    }

    [Fact]
    public void A_new_step_after_going_back_drops_the_forward_steps()
    {
        var history = With("/a", "/b", "/c");
        history.Back();
        history.Visited("/b", false);

        history.Visited("/d", true);

        Assert.False(history.CanGoForward);
        Assert.Equal("/b", history.Back());
    }

    [Fact]
    public void A_link_to_the_previous_page_is_a_new_step()
    {
        var history = With("/", "/findings", "/"); // Overview, Findings, then Overview in the menu

        Assert.Equal("/findings", history.Back());
    }

    [Fact]
    public void A_link_clicked_while_going_back_is_a_new_step()
    {
        var history = With("/a", "/b", "/c");
        history.Back();

        history.Visited("/d", true); // before /b arrived

        Assert.Equal("/b", history.Back());
    }

    [Fact]
    public void The_app_opening_a_page_itself_is_a_step()
    {
        var history = With("/a", "/b");

        history.Visited("/a", false); // e.g. Queries after deleting one

        Assert.Equal("/b", history.Back());
    }

    [Fact]
    public void Quick_clicks_end_on_the_last_page_asked_for()
    {
        var history = With("/a", "/b", "/c");
        history.Back();
        history.Back();

        history.Visited("/b", false); // both arrive after both clicks
        history.Visited("/a", false);

        Assert.Equal((false, true), (history.CanGoBack, history.CanGoForward));
        Assert.Equal("/b", history.Forward());
    }

    [Fact]
    public void The_same_address_again_is_not_a_step() => Assert.False(With("/a", "/a/").CanGoBack);

    [Fact]
    public void Another_query_on_the_same_page_is_a_step() =>
        Assert.Equal("/kubernetes", With("/kubernetes", "/kubernetes?tab=helm").Back());

    [Fact]
    public void Only_the_latest_steps_are_kept()
    {
        var history = new NavigationHistory(limit: 3);
        foreach (var url in new[] { "/1", "/2", "/3", "/4" })
            history.Visited(url, true);

        Assert.Equal("/3", history.Back());
        Assert.Equal("/2", history.Back());
        Assert.Null(history.Back());
    }
}
