using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Planning;

namespace OpsDashboard.Core.Changes;

public enum TimelineKind
{
    Change,
    Finding,
    PlannedWork,
}

/// <summary>One thing that happened: a change, a finding first raised, or planned work starting or ending.</summary>
public sealed record TimelineEntry(DateTimeOffset At, TimelineKind Kind, string Source, string Title)
{
    public string? Detail { get; init; }
    public string? Actor { get; init; }
    public ChangeKind? ChangeKind { get; init; }
    public Severity? Severity { get; init; }
    public string? EnvironmentName { get; init; }

    /// <summary>External link (the provider's portal, a pipeline run…).</summary>
    public string? Url { get; init; }

    /// <summary>In-app link, e.g. the finding.</summary>
    public string? Href { get; init; }

    public bool IsTrouble => Kind == TimelineKind.Finding && Severity >= Model.Severity.Warning;
}

public sealed record TimelineResult(IReadOnlyList<TimelineEntry> Entries, IReadOnlyList<BlindSpot> BlindSpots)
{
    /// <summary>Entries left off because they're about services the catalogue marks hidden.</summary>
    public int HiddenCount { get; init; }
}

public static class TimelineRules
{
    /// <summary>How far before the first sign of trouble a change counts as a suspect.</summary>
    public static readonly TimeSpan SuspectWindow = TimeSpan.FromHours(2);

    /// <summary>
    /// Entries matching a filter: every plain word must appear (title, detail, source, actor or environment) and no word
    /// starting with "-" may, e.g. <c>orders -nightly</c>.
    /// </summary>
    public static IEnumerable<TimelineEntry> Filter(IEnumerable<TimelineEntry> entries, string? filter)
    {
        var words = (filter ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
            return entries;
        var include = words.Where(w => !w.StartsWith('-')).ToList();
        var exclude = words.Where(w => w.StartsWith('-') && w.Length > 1).Select(w => w[1..]).ToList();
        return entries.Where(e =>
        {
            var text = $"{e.Title} {e.Detail} {e.Source} {e.Actor} {e.EnvironmentName}";
            return include.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase))
                && !exclude.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        });
    }

    /// <summary>The entry names a hidden service (as a whole word) in its title or detail.</summary>
    public static bool MentionsHidden(TimelineEntry entry, IReadOnlySet<string> hidden) =>
        hidden.Any(name => Regex.IsMatch($"{entry.Title} {entry.Detail}",
            $@"(?<![\w.-]){Regex.Escape(name)}(?![\w-])", RegexOptions.IgnoreCase));

    /// <summary>The earliest warning-or-worse finding: where the trouble shows up first.</summary>
    public static TimelineEntry? FirstTrouble(IEnumerable<TimelineEntry> entries) =>
        entries.Where(e => e.IsTrouble).MinBy(e => e.At);

    /// <summary>Changes in the two hours before the first sign of trouble, closest first: the likeliest causes.</summary>
    public static IReadOnlyList<TimelineEntry> Suspects(IReadOnlyList<TimelineEntry> entries)
    {
        if (FirstTrouble(entries) is not { } first)
            return [];
        return entries
            .Where(e => e.Kind != TimelineKind.Finding && e.At <= first.At && first.At - e.At <= SuspectWindow)
            .OrderByDescending(e => e.At)
            .ToList();
    }

    /// <summary>
    /// The timeline as Markdown for a ticket or post-mortem: the range, the first sign of trouble and likely causes, then
    /// every entry in order. Times are shown in <paramref name="zone"/> (local time by default).
    /// </summary>
    public static string ToMarkdown(IReadOnlyList<TimelineEntry> entries, DateTimeOffset from, DateTimeOffset to, string? environments, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        string At(DateTimeOffset t, string format = "HH:mm") => TimeZoneInfo.ConvertTime(t, zone).ToString(format, CultureInfo.InvariantCulture);
        string Line(TimelineEntry e)
        {
            var marker = e.Severity is { } s ? s switch { Severity.Critical or Severity.Error => "🔴 ", Severity.Warning => "🟠 ", _ => "🔵 " } : "";
            var title = e.Url is { } link && link.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? $"[{e.Title}]({link})" : e.Title;
            var extra = string.Join(" · ", new[] { e.Source, e.EnvironmentName, e.Actor, e.Detail }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return $"- **{At(e.At)}** {marker}{title}{(extra.Length > 0 ? $" — _{extra}_" : "")}";
        }

        var ordered = entries.OrderBy(e => e.At).ToList();
        var md = new StringBuilder();
        md.AppendLine($"### Timeline{(string.IsNullOrWhiteSpace(environments) ? "" : $" ({environments})")}: {At(from, "ddd dd MMM HH:mm")} → {At(to, "ddd dd MMM HH:mm")}");
        md.AppendLine();
        if (FirstTrouble(ordered) is { } first)
        {
            md.AppendLine($"**First sign of trouble:** {At(first.At)} {first.Title} ({first.Source})");
            var suspects = Suspects(ordered);
            md.AppendLine(suspects.Count == 0
                ? "**Likely causes:** no recorded changes in the 2 hours before it."
                : "**Likely causes** (changes in the 2 hours before it, closest first):");
            foreach (var s in suspects.Take(8))
                md.AppendLine($"- {(int)(first.At - s.At).TotalMinutes} min before: {s.Title} ({s.Source}{(s.Actor is null ? "" : $", {s.Actor}")})");
            md.AppendLine();
        }

        md.AppendLine("**Events**");
        md.AppendLine();
        var days = ordered.GroupBy(e => TimeZoneInfo.ConvertTime(e.At, zone).Date).ToList();
        foreach (var day in days)
        {
            if (days.Count > 1)
                md.AppendLine($"_{day.Key.ToString("dddd d MMMM", CultureInfo.InvariantCulture)}_");
            foreach (var e in day)
                md.AppendLine(Line(e));
        }
        if (ordered.Count == 0)
            md.AppendLine("Nothing recorded in this range.");
        return md.ToString().TrimEnd();
    }

    public static TimelineEntry FromChange(ChangeEvent c) => new(c.At, TimelineKind.Change, c.Source, c.Title)
    {
        Detail = c.Detail,
        Actor = c.Actor,
        ChangeKind = c.Kind,
        EnvironmentName = c.EnvironmentName,
        Url = c.Url,
        Href = c.Href,
    };

    public static TimelineEntry FromFinding(Finding f) => new(f.FirstSeen, TimelineKind.Finding, "Findings", f.Title)
    {
        Severity = f.Severity,
        EnvironmentName = f.EnvironmentName,
        Href = $"findings?key={Uri.EscapeDataString(f.Key)}",
        Detail = f.Occurrences > 1 ? $"Seen in {f.Occurrences} runs, last {f.LastSeen.ToLocalTime():dd MMM HH:mm}" : null,
    };

    /// <summary>Planned work's start and end, both shown even when the work covers all environments.</summary>
    public static IEnumerable<TimelineEntry> FromPlannedWork(PlannedWork w) =>
    [
        new(w.Start, TimelineKind.PlannedWork, TimelineService.PlannedWorkSource, $"Planned work started: {w.Title}")
        {
            Detail = $"{w.Where}; new findings held until it ends{(string.IsNullOrWhiteSpace(w.Note) ? "" : $". {w.Note}")}",
            Href = "planned-work",
        },
        new(w.End, TimelineKind.PlannedWork, TimelineService.PlannedWorkSource, $"Planned work ended: {w.Title}")
        {
            Detail = w.Where,
            Href = "planned-work",
        },
    ];
}

/// <summary>
/// Everything that happened in a time range on one timeline: changes from every plugin's change sources, findings as
/// they were first raised, and planned work. Lining these up is most of the work of finding what caused an incident.
/// </summary>
public sealed class TimelineService(ChangeService changes, FindingService findings, ServiceCatalogService catalog, PlannedWorkService plannedWork)
{
    public const string PlannedWorkSource = "Planned work";

    public bool HasChangeSources => changes.HasSources;

    public IReadOnlyList<string> ChangeSourceNames => changes.SourceNames;

    public async Task<TimelineResult> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, DateTimeOffset from, DateTimeOffset to,
        bool includeHidden, CancellationToken cancellationToken)
    {
        var changed = await changes.GetAsync(new ChangeQuery(environments, from, to), cancellationToken);
        var names = environments.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var raised = findings.All()
            .Where(f => f.FirstSeen >= from && f.FirstSeen <= to)
            .Where(f => f.EnvironmentName is null || names.Contains(f.EnvironmentName))
            .Select(TimelineRules.FromFinding);

        var planned = plannedWork.All()
            .Where(w => w.Environments.Count == 0 || w.Environments.Any(names.Contains))
            .SelectMany(TimelineRules.FromPlannedWork)
            .Where(e => e.At >= from && e.At <= to);

        var entries = changed.Changes.Select(TimelineRules.FromChange).Concat(raised).Concat(planned).OrderBy(e => e.At).ToList();
        IReadOnlySet<string> hidden = includeHidden ? new HashSet<string>() : catalog.HiddenNames();
        var shown = entries.Where(e => !TimelineRules.MentionsHidden(e, hidden)).ToList();
        return new TimelineResult(shown, changed.BlindSpots) { HiddenCount = entries.Count - shown.Count };
    }
}
