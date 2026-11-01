using OpsDashboard.Core.Model;
using OpsDashboard.Core.Pages;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class PageDataTests
{
    private readonly ManualTime _time = new(T0);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task Load(PageData<string> data, string value, params BlindSpot[] blindSpots) =>
        data.RefreshAsync(_ => Task.FromResult(new PageLoad<string>(value, blindSpots)), _ => Why(), _time, Token);

    private Task Fail(PageData<string> data) =>
        data.RefreshAsync(_ => throw new InvalidOperationException("boom"), _ => Why("failed"), _time, Token);

    [Fact]
    public async Task Successful_refresh_stores_value_time_and_blind_spots()
    {
        var data = new PageData<string>();
        var spot = new BlindSpot("s", "w", "r");

        await Load(data, "v1", spot);

        Assert.True(data.HasValue);
        Assert.Equal("v1", data.Value);
        Assert.Equal(T0, data.UpdatedAt);
        Assert.Equal([spot], data.BlindSpots);
        Assert.Null(data.Problem);
    }

    [Fact]
    public async Task Failed_refresh_keeps_the_old_data_and_records_the_problem()
    {
        var data = new PageData<string>();
        await Load(data, "v1");
        _time.Advance(TimeSpan.FromMinutes(3));

        await Fail(data);

        Assert.Equal("v1", data.Value);
        Assert.Equal(T0, data.UpdatedAt);
        Assert.Equal("failed", data.Problem!.Explanation.RuleId);
        Assert.Equal(T0.AddMinutes(3), data.Problem.At);
    }

    [Fact]
    public async Task Next_successful_refresh_clears_the_problem()
    {
        var data = new PageData<string>();
        await Fail(data);

        await Load(data, "v2");

        Assert.Null(data.Problem);
        Assert.Equal("v2", data.Value);
    }

    [Fact]
    public async Task Overlapping_refresh_is_skipped()
    {
        var data = new PageData<string>();
        var gate = new TaskCompletionSource<PageLoad<string>>();
        var first = data.RefreshAsync(_ => gate.Task, _ => Why(), _time, Token);

        Assert.True(data.IsRefreshing);
        Assert.False(await data.RefreshAsync(_ => Task.FromResult(new PageLoad<string>("x", [])), _ => Why(), _time, Token));

        gate.SetResult(new PageLoad<string>("first", []));
        Assert.True(await first);
        Assert.Equal("first", data.Value);
        Assert.False(data.IsRefreshing);
    }

    [Fact]
    public async Task Auto_refresh_is_due_after_the_interval_since_the_last_attempt()
    {
        var data = new PageData<string>();
        Assert.True(RefreshSchedule.IsDue(data, 60, T0));
        Assert.False(RefreshSchedule.IsDue(data, 0, T0));

        await Load(data, "v");
        Assert.False(RefreshSchedule.IsDue(data, 60, T0.AddSeconds(59)));
        Assert.True(RefreshSchedule.IsDue(data, 60, T0.AddSeconds(60)));

        _time.Advance(TimeSpan.FromSeconds(50));
        await Fail(data);
        Assert.False(RefreshSchedule.IsDue(data, 60, T0.AddSeconds(100)), "a failure counts as an attempt");
    }

    [Fact]
    public void Cache_returns_the_same_data_for_the_same_key()
    {
        var cache = new PageCache();

        Assert.Same(cache.Get<string>("a"), cache.Get<string>("a"));
        Assert.NotSame(cache.Get<string>("a"), cache.Get<string>("b"));
    }

    [Theory]
    [InlineData(10, "just now")]
    [InlineData(60, "1 min ago")]
    [InlineData(150, "2 min ago")]
    [InlineData(3600, "1 hour ago")]
    [InlineData(3 * 3600, "3 hours ago")]
    [InlineData(25 * 3600, "1 day ago")]
    [InlineData(72 * 3600, "3 days ago")]
    public void Ages_read_naturally(int seconds, string expected) =>
        Assert.Equal(expected, TimeText.Ago(TimeSpan.FromSeconds(seconds)));
}
