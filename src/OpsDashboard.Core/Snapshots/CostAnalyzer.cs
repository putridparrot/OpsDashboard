using System.Globalization;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Queries;

namespace OpsDashboard.Core.Snapshots;

public enum CostAlertKind
{
    /// <summary>A resource group's latest full day is well above its recent average.</summary>
    Spike,

    /// <summary>A service that cost nothing in the week before now does.</summary>
    NewService,
}

public sealed record CostAlert(CostAlertKind Kind, string ScopeId, string Group, string? Service, Money Latest, Money Baseline, DateOnly Day)
{
    public Severity Severity => Kind == CostAlertKind.NewService ? Severity.Info
        : Baseline.Amount > 0 && Latest.Amount > Baseline.Amount * 2 ? Severity.Error : Severity.Warning;

    public string Title => Kind == CostAlertKind.NewService
        ? $"New cost in {Group}: {Service}"
        : $"{Group} cost {(Baseline.Amount > 0 ? $"is up {(Latest.Amount - Baseline.Amount) / Baseline.Amount * 100:0}%" : "started")}";

    public string Detail => Kind == CostAlertKind.NewService
        ? $"{Service} has cost {Latest} since {Day:d MMM}. It cost nothing in the 7 days before."
        : $"{Latest} on {Day:ddd d MMM}, against an average of {Baseline} a day over the 7 days before.";
}

/// <summary>One row of the cost table.</summary>
/// <param name="Latest">The latest full day.</param>
/// <param name="Average">Per day over the 7 days before it.</param>
public sealed record CostRow(string Name, decimal MonthToDate, decimal Latest, decimal Average)
{
    public decimal? ChangePercent => Average > 0 ? (Latest - Average) / Average * 100 : null;
}

/// <summary>Finds cost problems in daily cost lines, and adds them up for the page. Pure, so it's unit tested.</summary>
public static class CostAnalyzer
{
    private const int BaselineDays = 7;

    /// <summary>
    /// The latest day with complete data. Today's is partial, and providers can be a day or two behind, so it's the last day
    /// before today that has any cost at all (at most 3 days back).
    /// </summary>
    public static DateOnly LatestDay(IReadOnlyList<CostLine> lines, DateOnly today) =>
        lines.Where(l => l.Date < today && l.Date >= today.AddDays(-3)).Select(l => l.Date).DefaultIfEmpty(today.AddDays(-1)).Max();

    public static IReadOnlyList<CostAlert> Analyze(IReadOnlyList<CostLine> lines, DateOnly today, decimal percentThreshold, decimal amountThreshold)
    {
        var alerts = new List<CostAlert>();
        var latestDay = LatestDay(lines, today);
        bool InBaseline(CostLine l) => l.Date < latestDay && l.Date >= latestDay.AddDays(-BaselineDays);

        foreach (var group in lines.GroupBy(l => (Scope: l.ScopeId.ToLowerInvariant(), Group: l.Group.ToLowerInvariant(), l.Currency)))
        {
            var (scope, name, currency) = (group.First().ScopeId, group.First().Group, group.Key.Currency);
            var baselineDays = group.Where(InBaseline).Select(l => l.Date).Distinct().Count();
            var baseline = baselineDays == 0 ? 0 : group.Where(InBaseline).Sum(l => l.Amount) / baselineDays;
            var latest = group.Where(l => l.Date == latestDay).Sum(l => l.Amount);
            var rise = latest - baseline;
            if (rise >= amountThreshold && (baseline <= 0 ? latest > 0 : rise / baseline * 100 >= percentThreshold))
                alerts.Add(new CostAlert(CostAlertKind.Spike, scope, name, null, new Money(latest, currency), new Money(baseline, currency), latestDay));

            // A group with no history at all is new, rather than a new service in it.
            if (baselineDays == 0)
                continue;
            foreach (var service in group.GroupBy(l => l.Service, StringComparer.OrdinalIgnoreCase))
            {
                var recent = service.Where(l => l.Date >= latestDay).Sum(l => l.Amount);
                if (recent > 0 && service.Where(InBaseline).Sum(l => l.Amount) == 0)
                    alerts.Add(new CostAlert(CostAlertKind.NewService, scope, name, service.Key, new Money(recent, currency), new Money(0, currency), latestDay));
            }
        }
        return alerts.OrderByDescending(a => a.Severity).ThenByDescending(a => a.Latest.Amount - a.Baseline.Amount).ToList();
    }

    public static IReadOnlyList<Money> MonthToDate(IEnumerable<CostLine> lines, DateOnly today) =>
        lines.Where(l => l.Date.Year == today.Year && l.Date.Month == today.Month)
            .GroupBy(l => l.Currency)
            .Select(g => new Money(g.Sum(l => l.Amount), g.Key))
            .OrderByDescending(m => m.Amount)
            .ToList();

    /// <summary>Cost per service or resource group, the dearest first. The lines should be in one currency.</summary>
    public static IReadOnlyList<CostRow> Breakdown(IReadOnlyList<CostLine> lines, DateOnly today, Func<CostLine, string> by)
    {
        var latestDay = LatestDay(lines, today);
        return lines.GroupBy(by, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CostRow(g.Key.Length > 0 ? g.Key : "(none)",
                g.Where(l => l.Date.Year == today.Year && l.Date.Month == today.Month).Sum(l => l.Amount),
                g.Where(l => l.Date == latestDay).Sum(l => l.Amount),
                g.Where(l => l.Date < latestDay && l.Date >= latestDay.AddDays(-BaselineDays)).Sum(l => l.Amount) / BaselineDays))
            .OrderByDescending(r => r.MonthToDate).ThenByDescending(r => r.Average)
            .ToList();
    }

    /// <summary>
    /// Daily cost as lines over time, one per service or resource group, up to the latest full day. Days without cost are zero.
    /// Null when there are too few days.
    /// </summary>
    public static TimeChartData? Chart(IReadOnlyList<CostLine> lines, DateOnly today, Func<CostLine, string> by)
    {
        if (lines.Count == 0)
            return null;
        var latestDay = LatestDay(lines, today);
        var first = lines.Min(l => l.Date);
        var days = Enumerable.Range(0, Math.Max(0, latestDay.DayNumber - first.DayNumber + 1)).Select(first.AddDays).ToList();
        var rows = lines.Where(l => l.Date <= latestDay).GroupBy(by, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Sum(l => l.Amount) != 0)
            .SelectMany(g =>
            {
                var perDay = g.GroupBy(l => l.Date).ToDictionary(d => d.Key, d => d.Sum(l => l.Amount));
                return days.Select(d => (IReadOnlyList<string?>)
                    [d.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), g.Key.Length > 0 ? g.Key : "(none)", perDay.GetValueOrDefault(d).ToString("0.00", CultureInfo.InvariantCulture)]);
            })
            .ToList();
        return TimeChartData.From(new QueryResult(["day", "name", "cost"], rows, false, TimeSpan.Zero));
    }
}
