using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Core.Tests;

public sealed class BoardTests
{
    [Fact]
    public void A_new_install_shows_the_default_board_until_it_is_changed()
    {
        var settings = new AppSettings();

        Assert.Same(Board.Defaults, Board.Cards(settings));
        Assert.True(Board.IsPinned(settings, CoreCardTypes.OpenFindings, null));
        Assert.Null(settings.OverviewCards);
    }

    [Fact]
    public void Pinning_adds_at_the_end_and_pinning_again_unpins()
    {
        var settings = new AppSettings();

        Board.Toggle(settings, "k8s.problems", "azure:/aks/dev", "dev-aks problems");
        Assert.Equal("dev-aks problems", Board.Cards(settings)[^1].Title);
        Assert.Equal(Board.Defaults.Count + 1, Board.Cards(settings).Count);

        Board.Toggle(settings, "k8s.problems", "AZURE:/AKS/DEV", "again");
        Assert.False(Board.IsPinned(settings, "k8s.problems", "azure:/aks/dev"));
        Assert.Equal(Board.Defaults.Count, Board.Cards(settings).Count);
    }

    [Fact]
    public void A_card_about_everything_and_one_about_a_cluster_are_different_pins()
    {
        var settings = new AppSettings { OverviewCards = [] };

        Board.Toggle(settings, "k8s.problems", null, "Kubernetes problems");
        Board.Toggle(settings, "k8s.problems", "azure:/aks/dev", "dev-aks problems");

        Assert.Equal(2, Board.Cards(settings).Count);
        Assert.True(Board.IsPinned(settings, "k8s.problems", null));
        Assert.True(Board.IsPinned(settings, "k8s.problems", ""));
    }

    [Fact]
    public void Cards_move_within_the_board_and_stop_at_its_ends()
    {
        var settings = new AppSettings { OverviewCards = [new("a", null, "A"), new("b", null, "B"), new("c", null, "C")] };

        Board.Move(settings, settings.OverviewCards[2], -1);
        Assert.Equal(["A", "C", "B"], Board.Cards(settings).Select(c => c.Title));

        Board.Move(settings, Board.Cards(settings)[0], -1);
        Board.Move(settings, Board.Cards(settings)[2], 1);
        Assert.Equal(["A", "C", "B"], Board.Cards(settings).Select(c => c.Title));

        Board.Remove(settings, Board.Cards(settings)[1]);
        Assert.Equal(["A", "B"], Board.Cards(settings).Select(c => c.Title));
    }

    [Fact]
    public void An_emptied_board_stays_empty_rather_than_going_back_to_the_defaults()
    {
        var settings = new AppSettings();
        foreach (var card in Board.Defaults)
            Board.Remove(settings, card);

        Assert.Empty(Board.Cards(settings));
    }
}
