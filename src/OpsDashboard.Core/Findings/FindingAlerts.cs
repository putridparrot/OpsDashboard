using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Findings;

/// <summary>Decides what's worth a desktop notification and what the tray icon should show.</summary>
public static class FindingAlerts
{
    public static Severity AlertAt => Severity.Error;

    /// <summary>Open Error/Critical findings that weren't open last time.</summary>
    public static IReadOnlyList<Finding> NewlyOpened(IReadOnlySet<string> previouslyOpen, IReadOnlyList<Finding> nowOpen) =>
        nowOpen.Where(f => f.Status == FindingStatus.Open && f.Severity >= AlertAt && !previouslyOpen.Contains(f.Key)).ToList();

    public static DesktopStatus Status(IReadOnlyList<Finding> open)
    {
        var active = open.Where(f => f.Status == FindingStatus.Open).ToList();
        Severity? worst = active.Count == 0 ? null : active.Max(f => f.Severity);
        var summary = active.Count switch
        {
            0 => "Nothing open",
            1 => $"1 open finding ({worst})",
            _ => $"{active.Count} open findings (worst: {worst})",
        };
        return new DesktopStatus(active.Count, worst, summary);
    }
}

/// <param name="Summary">Short enough for a tray tooltip.</param>
public sealed record DesktopStatus(int OpenCount, Severity? Worst, string Summary);
