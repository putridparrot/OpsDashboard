using System.Globalization;
using System.Text;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Timeline;

/// <summary>Merging, filtering and reading a timeline: the first sign of trouble and what changed just before. Pure, so unit tested.</summary>
public static class TimelineRules
{
    /// <summary>How far before the first sign of trouble a change counts as a likely cause.</summary>
    public static readonly TimeSpan SuspectWindow = TimeSpan.FromHours(2);

    /// <summary>Oldest first; the same event seen from several environments (a shared subscription) once, naming them all.</summary>
    public static IReadOnlyList<ChangeEvent> Merge(IEnumerable<ChangeEvent> events) =>
        events
            .GroupBy(e => (e.At, e.Source, e.Title, e.ResourceId))
            .Select(g => g.First() with
            {
                EnvironmentName = string.Join(", ", g.Select(e => e.EnvironmentName).Where(n => !string.IsNullOrEmpty(n)).Distinct()) is { Length: > 0 } names ? names : null,
            })
            .OrderBy(e => e.At)
            .ToList();

    /// <summary>A finding belongs to the environments shown if it names one of them, or none (app-wide).</summary>
    public static bool InEnvironments(string? environmentName, IReadOnlySet<string> names) =>
        string.IsNullOrEmpty(environmentName) || environmentName.Split(", ").Any(names.Contains);

    /// <summary>
    /// Events matching a filter: every plain word must appear (in the title, detail, source, actor, resource or
    /// environment) and no word starting with "-" may, e.g. <c>orders -noisy-host</c>.
    /// </summary>
    public static IEnumerable<ChangeEvent> Filter(IEnumerable<ChangeEvent> events, string? filter)
    {
        var words = (filter ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
            return events;
        var include = words.Where(w => !w.StartsWith('-')).ToList();
        var exclude = words.Where(w => w.StartsWith('-') && w.Length > 1).Select(w => w[1..]).ToList();
        return events.Where(e =>
        {
            var text = $"{e.Title} {e.Detail} {e.Source} {e.Actor} {e.ResourceId} {e.EnvironmentName}";
            return include.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase))
                && !exclude.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        });
    }

    /// <summary>The earliest alert, outage or finding of warning or worse: where the trouble shows up first.</summary>
    public static ChangeEvent? FirstTrouble(IEnumerable<ChangeEvent> events) => events.Where(e => e.IsTrouble).MinBy(e => e.At);

    /// <summary>Changes and deployments in the two hours before the first sign of trouble, closest first: the likeliest causes.</summary>
    public static IReadOnlyList<ChangeEvent> Suspects(IReadOnlyList<ChangeEvent> events) =>
        FirstTrouble(events) is not { } first
            ? []
            : events.Where(e => e.IsChange && e.At <= first.At && first.At - e.At <= SuspectWindow).OrderByDescending(e => e.At).ToList();

    /// <summary>
    /// The timeline as Markdown for a ticket or post-mortem: the range, the first sign of trouble and likely causes,
    /// then every event in order. Times are shown in <paramref name="zone"/> (local time by default).
    /// </summary>
    public static string ToMarkdown(IReadOnlyList<ChangeEvent> events, DateTimeOffset from, DateTimeOffset to, string? environments, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        string At(DateTimeOffset t, string format = "HH:mm") => TimeZoneInfo.ConvertTime(t, zone).ToString(format, CultureInfo.InvariantCulture);
        string Line(ChangeEvent e)
        {
            var marker = e.Severity is { } s ? s switch { Severity.Critical or Severity.Error => "🔴 ", Severity.Warning => "🟠 ", _ => "🔵 " } : "";
            var title = e.Link is { } link && link.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? $"[{e.Title}]({link})" : e.Title;
            var extra = string.Join(" · ", new[] { e.Source, e.Actor, e.Detail }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return $"- **{At(e.At)}** {marker}{title}{(extra.Length > 0 ? $" — _{extra}_" : "")}";
        }

        var md = new StringBuilder();
        md.AppendLine($"### Timeline{(string.IsNullOrEmpty(environments) ? "" : $" ({environments})")}: {At(from, "ddd dd MMM HH:mm")} → {At(to, "ddd dd MMM HH:mm")}");
        md.AppendLine();
        if (FirstTrouble(events) is { } first)
        {
            md.AppendLine($"**First sign of trouble:** {At(first.At)} {first.Title} ({first.Source})");
            var suspects = Suspects(events);
            md.AppendLine(suspects.Count == 0
                ? "**Likely causes:** no recorded changes in the 2 hours before it."
                : "**Likely causes** (changes in the 2 hours before it, closest first):");
            foreach (var s in suspects.Take(8))
                md.AppendLine($"- {(int)(first.At - s.At).TotalMinutes} min before: {s.Title} ({s.Source}{(s.Actor is null ? "" : $", {s.Actor}")})");
            md.AppendLine();
        }
        md.AppendLine("**Events**");
        md.AppendLine();
        var days = events.GroupBy(e => TimeZoneInfo.ConvertTime(e.At, zone).Date).ToList();
        foreach (var day in days)
        {
            if (days.Count > 1)
                md.AppendLine($"_{day.Key.ToString("dddd d MMMM", CultureInfo.InvariantCulture)}_");
            foreach (var e in day)
                md.AppendLine(Line(e));
        }
        if (events.Count == 0)
            md.AppendLine("Nothing recorded in this range.");
        return md.ToString().TrimEnd();
    }
}
