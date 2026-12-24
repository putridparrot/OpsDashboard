namespace OpsDashboard.Plugins.Redis.Tests;

public class BackplaneTests
{
    private static IReadOnlyList<BackplaneHub> Hubs(params string[] channels) => Backplane.Hubs(channels.ToDictionary(c => c, _ => 1L));

    [Fact]
    public void A_hub_is_worked_out_from_its_channels()
    {
        var hub = Assert.Single(Hubs(
            "MyApp.Hubs.ChatHub:all", "MyApp.Hubs.ChatHub:internal:groups",
            "MyApp.Hubs.ChatHub:internal:ack:web-1_abc", "MyApp.Hubs.ChatHub:internal:return:web-1_abc", "MyApp.Hubs.ChatHub:internal:ack:web-2_def",
            "MyApp.Hubs.ChatHub:connection:c1", "MyApp.Hubs.ChatHub:connection:c2", "MyApp.Hubs.ChatHub:group:room", "MyApp.Hubs.ChatHub:user:u1"));

        Assert.Equal(new BackplaneHub("ChatHub", "MyApp.Hubs.ChatHub", Servers: 2, Connections: 2, Groups: 1, Users: 1), hub);
    }

    [Fact]
    public void Servers_come_from_subscribers_when_there_are_no_server_channels() =>
        Assert.Equal(3, Assert.Single(Backplane.Hubs(new Dictionary<string, long> { ["App.NewsHub:all"] = 3 })).Servers);

    [Fact]
    public void The_busiest_hub_is_first() =>
        Assert.Equal(["B", "A"], Hubs("App.A:all", "App.B:all", "App.B:connection:1").Select(h => h.Hub));

    [Fact]
    public void Names_that_look_like_other_channels_stay_in_their_group()
    {
        var hub = Assert.Single(Hubs("App.ChatHub:group:x:all", "App.ChatHub:group:x:user:y"));

        Assert.Equal((2, 0), (hub.Groups, hub.Users));
    }

    [Fact]
    public void Channels_which_are_not_a_hubs_are_ignored() => Assert.Empty(Hubs("orders", "cache:allocations", ":all"));

    [Fact]
    public void A_prefix_that_starts_like_a_marker_keeps_its_hub() =>
        Assert.Equal("app:alliance", Assert.Single(Hubs("app:alliance:all", "app:alliance:connection:1")).FullName);
}
