using System.Globalization;
using System.Text.RegularExpressions;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Signals;

public sealed record SignalPoint(DateTimeOffset At, double Value);

/// <summary>One measured thing over time, e.g. dead letters on sb-prod/orders/billing in prod.</summary>
public sealed record SignalSeries
{
    public required string Metric { get; init; }
    public required string Subject { get; init; }
    public string EnvironmentName { get; init; } = "";

    /// <summary>The <see cref="ISignalSource"/> that measured it.</summary>
    public string Source { get; init; } = "";
    public string? Provider { get; init; }
    public string? ResourceId { get; init; }
    public double? Limit { get; init; }
    public string? Href { get; init; }

    /// <summary>Oldest first.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<SignalPoint> Points { get; init; } = [];

    public string Key => KeyFor(EnvironmentName, Metric, Subject);

    [System.Text.Json.Serialization.JsonIgnore]
    public SignalPoint? Latest => Points.Count > 0 ? Points[^1] : null;

    public static string KeyFor(string? environment, string metric, string subject) => $"{environment}|{metric}|{subject}".ToLowerInvariant();

    /// <summary>The value as it stood at a time: the last point at or before it, or the oldest point if history starts later.</summary>
    public SignalPoint? ValueAt(DateTimeOffset at) => Points.LastOrDefault(p => p.At <= at) ?? Points.FirstOrDefault();
}

/// <summary>The user's rule: flag when a metric does something. Kept with the settings, so it's exported with them.</summary>
public sealed class SignalRule
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    /// <summary>What it means when it fires, shown on the finding.</summary>
    public string? Description { get; set; }

    public string Metric { get; set; } = "";

    /// <summary>Which subjects: blank for all, otherwise text to match, with * as a wildcard (e.g. <c>*/orders/*</c>).</summary>
    public string? Subject { get; set; }

    /// <summary>Environment names; empty means all.</summary>
    public List<string> Environments { get; set; } = [];

    public SignalCondition Condition { get; set; } = SignalCondition.IncreasedBy;

    public double Threshold { get; set; }

    /// <summary>Look-back for increases, trends and "unchanged".</summary>
    public double WindowHours { get; set; } = 1;

    public Severity Severity { get; set; } = Severity.Warning;

    public SignalRule Copy() => new()
    {
        Id = Id, Name = Name, Description = Description, Metric = Metric, Subject = Subject, Environments = [.. Environments],
        Condition = Condition, Threshold = Threshold, WindowHours = WindowHours, Severity = Severity,
    };
}

/// <summary>When a series reaches its limit at its current rate. <see cref="Until"/> is zero when it's already there.</summary>
public sealed record SignalForecast(TimeSpan Until, double PerDay);

/// <summary>Decides whether a rule fires for a series. Pure, so it is unit tested.</summary>
public static class SignalRules
{
    /// <summary>Look-back for the trend when a series is forecast without a rule (the values table).</summary>
    public const double DefaultForecastHours = 72;

    /// <summary>History is kept this long, so no window can be longer.</summary>
    public const double MaxWindowHours = 24 * 30;

    public static bool UsesWindow(SignalCondition condition) => condition is SignalCondition.IncreasedBy or SignalCondition.IncreasedByPercent
        or SignalCondition.DecreasedByPercent or SignalCondition.Unchanged or SignalCondition.ReachesLimitWithin;

    public static bool UsesThreshold(SignalCondition condition) => condition is not (SignalCondition.Unchanged or SignalCondition.Changed);

    /// <summary>Problems with a rule as entered, or none.</summary>
    public static IReadOnlyList<string> Validate(SignalRule rule)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rule.Name))
            errors.Add("Give the rule a name.");
        if (string.IsNullOrWhiteSpace(rule.Metric))
            errors.Add("Pick a signal.");
        if (UsesWindow(rule.Condition) && rule.WindowHours is not (> 0 and <= MaxWindowHours))
            errors.Add($"The window must be more than 0 and at most {MaxWindowHours:0} hours: history is kept for 30 days.");
        if (UsesThreshold(rule.Condition) && !double.IsFinite(rule.Threshold))
            errors.Add("Enter a number to compare with.");
        if (rule.Condition == SignalCondition.ReachesLimitWithin && rule.Threshold <= 0)
            errors.Add("Enter how many days ahead to warn.");
        return errors;
    }

    /// <summary>
    /// When the series reaches its limit if it keeps rising at its rate over the window (a least-squares line); null
    /// when it has no limit, isn't rising, or the history is too short to judge.
    /// </summary>
    public static SignalForecast? Forecast(SignalSeries series, DateTimeOffset now, double windowHours)
    {
        if (series.Limit is not > 0 || series.Latest is not { } latest)
            return null;
        var limit = series.Limit.Value;
        if (latest.Value >= limit)
            return new SignalForecast(TimeSpan.Zero, 0);

        // A line through a few minutes of points is noise: want three points over a quarter of the window.
        windowHours = Math.Max(windowHours, 1);
        var from = now - TimeSpan.FromHours(windowHours);
        var points = series.Points.Where(p => p.At >= from).ToList();
        if (points.Count < 3 || points[^1].At - points[0].At < TimeSpan.FromHours(windowHours / 4))
            return null;

        var origin = points[0].At;
        var xs = points.Select(p => (p.At - origin).TotalDays).ToList();
        var (meanX, meanY) = (xs.Average(), points.Average(p => p.Value));
        var spread = xs.Sum(x => (x - meanX) * (x - meanX));
        if (spread == 0)
            return null;
        var perDay = xs.Zip(points).Sum(z => (z.First - meanX) * (z.Second.Value - meanY)) / spread;
        if (perDay <= 0)
            return null;
        var days = (limit - latest.Value) / perDay;
        return days > 3650 ? null : new SignalForecast(TimeSpan.FromDays(days), perDay);
    }

    public static bool Matches(SignalRule rule, SignalSeries series)
    {
        if (!rule.Metric.Equals(series.Metric, StringComparison.OrdinalIgnoreCase))
            return false;
        if (rule.Environments.Count > 0 && !rule.Environments.Contains(series.EnvironmentName, StringComparer.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(rule.Subject))
            return true;
        var pattern = rule.Subject.Trim();
        return pattern.Contains('*')
            ? Regex.IsMatch(series.Subject, "^" + Regex.Escape(pattern).Replace(@"\*", ".*") + "$", RegexOptions.IgnoreCase)
            : series.Subject.Contains(pattern, StringComparison.OrdinalIgnoreCase);
    }

    /// <returns>Why it fires, or null when it doesn't.</returns>
    public static string? Evaluate(SignalRule rule, SignalSeries series, DateTimeOffset now, string unit = "")
    {
        if (series.Latest is not { } latest)
            return null;
        var value = latest.Value;
        var window = TimeSpan.FromHours(Math.Max(rule.WindowHours, 0));
        string V(double v) => Value(v, unit);

        switch (rule.Condition)
        {
            case SignalCondition.Above:
                return value > rule.Threshold ? $"{V(value)}, above {V(rule.Threshold)}" : null;

            case SignalCondition.Below:
                return value < rule.Threshold ? $"{V(value)}, below {V(rule.Threshold)}" : null;

            case SignalCondition.IncreasedBy or SignalCondition.IncreasedByPercent:
            {
                if (Before() is not { } before || value <= before.Value)
                    return null;
                var rise = value - before.Value;
                var since = $"since {Span(now - before.At)} ago ({Value(before.Value)} → {Value(value)})";
                if (rule.Condition == SignalCondition.IncreasedBy)
                    return rise > rule.Threshold ? $"up {V(rise)} {since}" : null;
                if (before.Value <= 0)
                    return $"up from zero {since}";
                var percent = 100 * rise / before.Value;
                return percent > rule.Threshold ? $"up {percent:0.#}% {since}" : null;
            }

            case SignalCondition.DecreasedByPercent:
            {
                if (Before() is not { Value: > 0 } before)
                    return null;
                var drop = 100 * (before.Value - value) / before.Value;
                return drop > rule.Threshold ? $"down {drop:0.#}% since {Span(now - before.At)} ago ({Value(before.Value)} → {Value(value)})" : null;
            }

            case SignalCondition.PercentOfLimitAbove:
            {
                if (series.Limit is not > 0)
                    return null;
                var used = 100 * value / series.Limit.Value;
                return used > rule.Threshold ? $"{used:0.#}% of its limit ({V(value)} of {V(series.Limit.Value)})" : null;
            }

            case SignalCondition.ReachesLimitWithin:
            {
                if (Forecast(series, now, rule.WindowHours) is not { } forecast || forecast.Until > TimeSpan.FromDays(rule.Threshold))
                    return null;
                return forecast.Until == TimeSpan.Zero
                    ? $"already at its limit ({V(value)} of {V(series.Limit!.Value)})"
                    : $"at this rate reaches its limit in about {Span(forecast.Until)} (rising {V(forecast.PerDay)} a day; {V(value)} of {V(series.Limit!.Value)})";
            }

            case SignalCondition.Unchanged:
            {
                // Only judge once the history covers the whole window.
                if (series.Points[0].At > now - window)
                    return null;
                var changedAt = series.Points[0].At;
                for (var i = series.Points.Count - 1; i > 0; i--)
                {
                    if (series.Points[i].Value != series.Points[i - 1].Value)
                    {
                        changedAt = series.Points[i].At;
                        break;
                    }
                }
                return now - changedAt >= window ? $"stuck at {V(value)} for {Span(now - changedAt)}" : null;
            }

            case SignalCondition.Changed:
                return series.Points.Count > 1 && series.Points[^2].Value is var previous && previous != value
                    ? $"changed from {V(previous)} to {V(value)}"
                    : null;

            default:
                return null;
        }

        SignalPoint? Before() => series.ValueAt(now - window) is { } p && p.At != latest.At ? p : null;
    }

    /// <summary>The rule in words, e.g. "Dead letters for orders in prod: goes up at all within 1 h".</summary>
    public static string Describe(SignalRule rule, string metricTitle, string unit = "")
    {
        var condition = rule.Condition switch
        {
            SignalCondition.Above => $"above {Value(rule.Threshold, unit)}",
            SignalCondition.Below => $"below {Value(rule.Threshold, unit)}",
            SignalCondition.IncreasedBy when rule.Threshold == 0 => $"goes up at all within {Hours(rule.WindowHours)}",
            SignalCondition.IncreasedBy => $"up by more than {Value(rule.Threshold, unit)} within {Hours(rule.WindowHours)}",
            SignalCondition.IncreasedByPercent => $"up by more than {rule.Threshold:0.#}% within {Hours(rule.WindowHours)}",
            SignalCondition.DecreasedByPercent => $"down by more than {rule.Threshold:0.#}% within {Hours(rule.WindowHours)}",
            SignalCondition.PercentOfLimitAbove => $"over {rule.Threshold:0.#}% of its limit",
            SignalCondition.Unchanged => $"unchanged for {Hours(rule.WindowHours)}",
            SignalCondition.ReachesLimitWithin => $"at its rate over {Hours(rule.WindowHours)}, reaches its limit within {rule.Threshold:0.#} day{(rule.Threshold == 1 ? "" : "s")}",
            _ => "changes",
        };
        var subject = string.IsNullOrWhiteSpace(rule.Subject) ? "" : $" for {rule.Subject.Trim()}";
        var environments = rule.Environments.Count > 0 ? $" in {string.Join(", ", rule.Environments)}" : "";
        return $"{metricTitle}{subject}{environments}: {condition}";
    }

    public static string Value(double value, string unit = "")
    {
        var number = Math.Abs(value) >= 100 || value == Math.Floor(value)
            ? value.ToString("N0", CultureInfo.CurrentCulture)
            : value.ToString("0.##", CultureInfo.CurrentCulture);
        return unit.Length == 0 ? number : unit == "%" ? number + "%" : $"{number} {unit}";
    }

    public static string Span(TimeSpan span) => Hours(span.TotalHours);

    private static string Hours(double hours) => hours >= 48 ? $"{hours / 24:0.#} days" : hours >= 1 ? $"{hours:0.#} h" : $"{hours * 60:0} min";
}
