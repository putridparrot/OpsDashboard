using System.Globalization;

namespace OpsDashboard.Core.Queries;

public sealed record TimePoint(DateTimeOffset At, double Value);

/// <param name="Slot">Its place in the colour order, so it keeps its colour whichever panel it's in.</param>
public sealed record TimeSeries(string Name, int Slot, IReadOnlyList<TimePoint> Points)
{
    public double Max => Points.Max(p => p.Value);
}

/// <summary>A query result that reads as lines over time. Each panel has one scale; lines of very different sizes get their own.</summary>
/// <param name="Left">How many lines were left out because there were too many to tell apart.</param>
public sealed record TimeChartData(IReadOnlyList<IReadOnlyList<TimeSeries>> Panels, DateTimeOffset Start, DateTimeOffset End, int Left)
{
    public const int MaxSeries = 8;

    /// <summary>One line this many times taller than another would flatten it, so they're drawn on separate scales.</summary>
    private const double SameScale = 25;

    // As query providers format times: UTC.
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>
    /// Lines from a result with one time column and numbers: each numeric column is a line, or, with one number and one
    /// text column (<c>by bin(timestamp, 1h), name</c>), each text value is. Null when the result isn't that shape, such as raw rows.
    /// </summary>
    public static TimeChartData? From(QueryResult result)
    {
        if (result.Rows.Count < 3)
            return null;
        int? time = null;
        var numbers = new List<int>();
        var texts = new List<int>();
        for (var i = 0; i < result.Columns.Count; i++)
        {
            var values = result.Rows.Select(r => r[i]).Where(v => !string.IsNullOrEmpty(v)).ToList();
            if (values.Count == 0)
                continue;
            if (values.All(v => Time(v) is not null))
            {
                if (time is not null)
                    return null;
                time = i;
            }
            else if (values.All(v => Number(v) is not null))
                numbers.Add(i);
            else
                texts.Add(i);
        }
        if (time is not { } t || numbers.Count == 0 || texts.Count > 1 || (texts.Count == 1 && numbers.Count > 1))
            return null;

        var lines = (texts.Count == 1
                ? result.Rows.GroupBy(r => string.IsNullOrEmpty(r[texts[0]]) ? "(empty)" : r[texts[0]]!).Select(g => (Name: g.Key, Points: Points(g, t, numbers[0])))
                : numbers.Select(n => (Name: result.Columns[n], Points: Points(result.Rows, t, n))))
            .Where(l => l.Points.Count > 0)
            .ToList();
        // Several values at one time isn't a line (raw rows rather than a summary).
        if (lines.Count == 0 || lines.Any(l => l.Points.Zip(l.Points.Skip(1)).Any(p => p.First.At == p.Second.At)) || lines.All(l => l.Points.Count < 2))
            return null;

        var kept = lines.Count <= MaxSeries ? lines : lines.OrderByDescending(l => l.Points.Sum(p => Math.Abs(p.Value))).Take(MaxSeries).ToList();
        var series = kept.Select((l, i) => new TimeSeries(l.Name, i, l.Points)).ToList();
        var from = series.Min(s => s.Points[0].At);
        var to = series.Max(s => s.Points[^1].At);
        return from == to ? null : new TimeChartData(ByScale(series), from, to, lines.Count - kept.Count);
    }

    private static IReadOnlyList<IReadOnlyList<TimeSeries>> ByScale(IReadOnlyList<TimeSeries> series)
    {
        var panels = new List<List<TimeSeries>>();
        foreach (var s in series.OrderByDescending(Size))
        {
            // An all-zero line fits any scale.
            var panel = panels.FirstOrDefault(p => Size(s) == 0 || Size(p[0]) <= Size(s) * SameScale);
            if (panel is null)
                panels.Add([s]);
            else
                panel.Add(s);
        }
        return panels.Select(p => (IReadOnlyList<TimeSeries>)p.OrderBy(s => s.Slot).ToList()).ToList();

        static double Size(TimeSeries s) => s.Points.Max(p => Math.Abs(p.Value));
    }

    private static List<TimePoint> Points(IEnumerable<IReadOnlyList<string?>> rows, int time, int number) =>
        rows.Select(r => (At: Time(r[time]), Value: Number(r[number])))
            .Where(x => x is { At: not null, Value: not null })
            .Select(x => new TimePoint(x.At!.Value, x.Value!.Value))
            .OrderBy(p => p.At)
            .ToList();

    private static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParseExact(text, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;

    /// <summary>Clean axis values from the lowest to the highest, always including zero.</summary>
    public static IReadOnlyList<double> Ticks(double min, double max)
    {
        (min, max) = (Math.Min(0, min), Math.Max(0, max));
        if (max - min <= 0)
            max = 1;
        var rough = (max - min) / 4;
        var power = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        var step = new[] { 1, 2, 2.5, 5, 10 }.Select(m => m * power).First(s => s >= rough * 0.999);
        var first = Math.Floor(min / step);
        var last = Math.Ceiling(max / step - 1e-9);
        return Enumerable.Range(0, (int)(last - first) + 1).Select(i => Math.Round((first + i) * step, 10)).ToList();
    }
}
