using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Queries;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public class TimeChartTests
{
    private static QueryResult Result(string[] columns, params string?[][] rows) => new(columns, rows, false, TimeSpan.Zero);

    private static string At(int hour) => $"2026-11-01 {hour:00}:00:00";

    [Fact]
    public void Each_number_column_is_a_line_and_very_different_sizes_get_their_own_scale()
    {
        var chart = TimeChartData.From(Result(["timestamp", "requests", "failed", "p95"], [At(3), "9000", "0", "9"], [At(1), "10000", "0", "10"], [At(2), "8000", "0", "12"]))!;

        Assert.Equal([["requests", "failed"], ["p95"]], chart.Panels.Select(p => p.Select(s => s.Name)));
        Assert.Equal([10000d, 8000, 9000], chart.Panels[0][0].Points.Select(p => p.Value));
        Assert.Equal((new DateTimeOffset(2026, 11, 1, 1, 0, 0, TimeSpan.Zero), 2), (chart.Start, chart.Panels[1][0].Slot));
    }

    [Fact]
    public void One_text_column_splits_the_number_into_lines_with_the_biggest_kept()
    {
        var rows = Enumerable.Range(0, 10).SelectMany(s => Enumerable.Range(1, 3).Select(h => new[] { At(h), $"svc{s}", $"{s + 1}" })).ToArray();

        var chart = TimeChartData.From(Result(["timestamp", "name", "count_"], rows))!;

        Assert.Equal(2, chart.Left);
        var names = chart.Panels.SelectMany(p => p).Select(s => s.Name).ToList();
        Assert.Equal(TimeChartData.MaxSeries, names.Count);
        Assert.DoesNotContain("svc0", names);
    }

    [Fact]
    public void Raw_rows_and_results_without_a_time_are_not_charts()
    {
        Assert.Null(TimeChartData.From(Result(["name", "n"], ["a", "1"], ["b", "2"], ["c", "3"])));
        Assert.Null(TimeChartData.From(Result(["timestamp", "message", "id"], [At(1), "a", "x"], [At(2), "b", "y"], [At(3), "c", "z"])));
        Assert.Null(TimeChartData.From(Result(["timestamp", "duration"], [At(1), "1"], [At(1), "2"], [At(2), "3"])));
        Assert.Null(TimeChartData.From(Result(["first", "last", "n"], [At(1), At(2), "1"], [At(2), At(3), "1"], [At(3), At(4), "1"])));
    }

    [Theory]
    [InlineData(0, 97, new[] { 0d, 25, 50, 75, 100 })]
    [InlineData(0, 0, new[] { 0d, 0.25, 0.5, 0.75, 1 })]
    [InlineData(-3, 5, new[] { -4d, -2, 0, 2, 4, 6 })]
    public void Ticks_are_round_and_include_zero(double min, double max, double[] expected) => Assert.Equal(expected, TimeChartData.Ticks(min, max));

    [Fact]
    public void Deployments_marked_are_the_querys_environments()
    {
        const string sub = "11111111-1111-1111-1111-111111111111";
        var dev = Env("dev", Scope($"{sub}/rg-dev", kind: ScopeKinds.ResourceGroup));
        var prod = Env("prod", Scope($"/subscriptions/{sub}/resourceGroups/RG-prod", kind: ScopeKinds.ResourceGroup));
        IReadOnlyList<EnvironmentDefinition> all = [dev, prod];
        string Target(string group) => $"/subscriptions/{sub}/resourceGroups/{group}/providers/x/y/z";

        Assert.Equal([dev], QueryRules.EnvironmentsOf(new SavedQuery { Provider = "fake", EnvironmentId = dev.Id }, all));
        Assert.Equal([prod], QueryRules.EnvironmentsOf(new SavedQuery { Provider = "fake", TargetId = Target("rg-prod") }, all));
        Assert.Equal([dev], QueryRules.EnvironmentsOf(new SavedQuery { Provider = "fake", TargetId = Target("rg-dev") }, all));
        Assert.Equal(all, QueryRules.EnvironmentsOf(new SavedQuery { Provider = "fake", TargetId = Target("elsewhere") }, all));
        Assert.Equal(all, QueryRules.EnvironmentsOf(new SavedQuery { Provider = "fake" }, all));
    }
}
