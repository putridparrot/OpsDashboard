using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Telemetry;

/// <summary>Requests in one look-back window: all, failed, and slower than the latency target.</summary>
public sealed record SloCounts(double Total, double Failed, double Slow)
{
    public static readonly SloCounts Zero = new(0, 0, 0);

    public static SloCounts operator +(SloCounts a, SloCounts b) => new(a.Total + b.Total, a.Failed + b.Failed, a.Slow + b.Slow);
}

/// <summary>A service's requests over the windows the burn-rate checks use, plus its whole target window.</summary>
public sealed record SloWindows(SloCounts Last5m, SloCounts Last30m, SloCounts Last1h, SloCounts Last6h, SloCounts Window)
{
    public static readonly SloWindows Zero = new(SloCounts.Zero, SloCounts.Zero, SloCounts.Zero, SloCounts.Zero, SloCounts.Zero);

    /// <summary>A service reporting to more than one telemetry resource: the counts added up.</summary>
    public static SloWindows operator +(SloWindows a, SloWindows b) =>
        new(a.Last5m + b.Last5m, a.Last30m + b.Last30m, a.Last1h + b.Last1h, a.Last6h + b.Last6h, a.Window + b.Window);
}

public enum SloKind { Availability, Latency }

public enum SloState
{
    /// <summary>Within budget and not burning it unusually fast.</summary>
    Ok,

    /// <summary>Spending the budget about 6× faster than sustainable over the last 6 hours: a slow leak.</summary>
    SlowBurn,

    /// <summary>Spending it about 14× faster than sustainable over the last hour: the month's budget goes in ~2 days.</summary>
    FastBurn,

    /// <summary>The window's budget is used up: the target is already missed.</summary>
    Exhausted,

    /// <summary>Too few requests to judge.</summary>
    NoData,
}

/// <summary>One target (availability or latency) for one service in one environment, judged.</summary>
public sealed record SloStatus(string Service, string Environment, SloKind Kind, double TargetPercent, SloState State)
{
    /// <summary>Share of good requests over the whole window, e.g. 99.62.</summary>
    public double AchievedPercent { get; init; }

    /// <summary>How much of the window's error budget is left, 100 = untouched, 0 or less = spent.</summary>
    public double BudgetLeftPercent { get; init; }

    /// <summary>How many times faster than sustainable the budget is being spent (1 = exactly on budget).</summary>
    public double Burn1h { get; init; }
    public double Burn6h { get; init; }

    /// <summary>At the last hour's rate, how long until the budget is gone; null if not burning.</summary>
    public TimeSpan? ExhaustedIn { get; init; }

    public string Label => Kind == SloKind.Availability ? $"{TargetPercent:0.###}% succeed" : $"{TargetPercent:0.#}% fast";
}

/// <summary>
/// Error budgets and burn rates, as in Google's SRE workbook: alert when the budget is being spent so fast the target
/// will be missed (14.4× over 1 h and 5 min, or 6× over 6 h and 30 min), not on every blip. Pure, so it is unit tested.
/// </summary>
public static class SloRules
{
    public const double FastBurn = 14.4;
    public const double SlowBurn = 6;

    /// <summary>Requests in the last hour (or 6 h) below which burn rates mean little.</summary>
    public const double MinRequestsFast = 50;
    public const double MinRequestsSlow = 100;

    /// <summary>Burn rate: the bad share divided by the allowed bad share. 1 means spending exactly the budget.</summary>
    public static double Burn(double bad, double total, double targetPercent) =>
        total <= 0 || targetPercent >= 100 ? 0 : bad / total / (1 - targetPercent / 100);

    public static IReadOnlyList<SloStatus> Judge(string service, string environment, ServiceTarget target, SloWindows w)
    {
        var results = new List<SloStatus>();
        if (target.AvailabilityPercent is > 0 and < 100 and var availability)
        {
            results.Add(JudgeOne(service, environment, SloKind.Availability, availability, target.WindowDays, w, c => c.Failed));
        }
        if (target.LatencyMs is > 0 && target.LatencyPercent is > 0 and < 100)
        {
            results.Add(JudgeOne(service, environment, SloKind.Latency, target.LatencyPercent, target.WindowDays, w, c => c.Slow));
        }
        return results;
    }

    private static SloStatus JudgeOne(string service, string environment, SloKind kind, double targetPercent, int windowDays, SloWindows w, Func<SloCounts, double> bad)
    {
        if (w.Window.Total < MinRequestsFast)
        {
            return new SloStatus(service, environment, kind, targetPercent, SloState.NoData) { AchievedPercent = 100, BudgetLeftPercent = 100 };
        }
        var allowed = w.Window.Total * (1 - targetPercent / 100);
        var budgetLeft = allowed <= 0 ? 0 : 100 * (1 - bad(w.Window) / allowed);
        var burn5m = Burn(bad(w.Last5m), w.Last5m.Total, targetPercent);
        var burn30m = Burn(bad(w.Last30m), w.Last30m.Total, targetPercent);
        var burn1h = Burn(bad(w.Last1h), w.Last1h.Total, targetPercent);
        var burn6h = Burn(bad(w.Last6h), w.Last6h.Total, targetPercent);

        var state = budgetLeft <= 0 ? SloState.Exhausted
            : burn1h >= FastBurn && burn5m >= FastBurn && w.Last1h.Total >= MinRequestsFast ? SloState.FastBurn
            : burn6h >= SlowBurn && burn30m >= SlowBurn && w.Last6h.Total >= MinRequestsSlow ? SloState.SlowBurn
            : SloState.Ok;

        // The whole window's budget lasts windowDays at burn 1; what's left lasts proportionally less at the current burn.
        TimeSpan? exhaustedIn = burn1h > 1 && budgetLeft > 0 ? TimeSpan.FromDays(windowDays * budgetLeft / 100 / burn1h) : null;
        return new SloStatus(service, environment, kind, targetPercent, state)
        {
            AchievedPercent = Math.Round(100 * (1 - bad(w.Window) / w.Window.Total), 3),
            BudgetLeftPercent = Math.Round(budgetLeft, 1),
            Burn1h = Math.Round(burn1h, 1),
            Burn6h = Math.Round(burn6h, 1),
            ExhaustedIn = exhaustedIn,
        };
    }

    /// <summary>The finding for a status that needs attention, or null.</summary>
    public static (Severity Severity, string Title, string Detail)? Problem(SloStatus s, int windowDays)
    {
        var what = s.Kind == SloKind.Availability ? "availability" : "latency";
        var facts = $"Target {s.Label} over {windowDays} days; achieved {s.AchievedPercent:0.###}%, {Math.Max(s.BudgetLeftPercent, 0):0.#}% of the error budget left. " +
                    $"Burning {s.Burn1h:0.#}× over the last hour, {s.Burn6h:0.#}× over 6 hours (1× = exactly on budget).";
        return s.State switch
        {
            SloState.Exhausted => (Severity.Error, $"{s.Service} ({s.Environment}) has missed its {what} target", facts),
            SloState.FastBurn => (Severity.Error, $"{s.Service} ({s.Environment}) is burning its {what} budget fast",
                $"{facts} At this rate the budget is gone in {Duration(s.ExhaustedIn)}."),
            SloState.SlowBurn => (Severity.Warning, $"{s.Service} ({s.Environment}) is steadily eating its {what} budget",
                $"{facts} Not urgent, but the target will be missed if it carries on."),
            _ => null,
        };
    }

    public static string Duration(TimeSpan? span) => span is not { } t ? "—"
        : t.TotalDays >= 2 ? $"{t.TotalDays:0} days" : t.TotalHours >= 1 ? $"{t.TotalHours:0} hours" : $"{Math.Max(t.TotalMinutes, 1):0} minutes";
}
