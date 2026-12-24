using System.Globalization;
using System.Text;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Digest;

/// <summary>A digest: one section per contributor plus findings, those that need attention first.</summary>
public sealed record DigestReport(DigestScope Scope, IReadOnlyList<DigestSection> Sections, IReadOnlyList<BlindSpot> BlindSpots, DateTimeOffset Created)
{
    public int NeedingAttention => Sections.Count(s => s.NeedsAttention);
}

/// <summary>
/// "What happened since yesterday": asks every <see cref="IDigestContributor"/> for a section and adds the findings opened
/// in the period. A contributor that fails becomes a blind spot rather than spoiling the rest.
/// </summary>
public sealed class DigestService(IEnumerable<IDigestContributor> contributors, FindingService findings, ExplanationEngine explanations, TimeProvider time)
{
    private readonly IReadOnlyList<IDigestContributor> _contributors = contributors.ToList();

    /// <summary>Since this time yesterday, or since Friday on a Monday so the weekend is covered.</summary>
    public static DateTimeOffset DefaultSince(DateTimeOffset now, TimeZoneInfo zone) =>
        now.AddHours(TimeZoneInfo.ConvertTime(now, zone).DayOfWeek == DayOfWeek.Monday ? -72 : -24);

    public DigestScope DefaultScope(IReadOnlyList<EnvironmentDefinition> environments) =>
        new(environments, DefaultSince(time.GetUtcNow(), time.LocalTimeZone));

    public async Task<DigestReport> BuildAsync(DigestScope scope, CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(_contributors.Select(async c =>
        {
            try
            {
                return (c.Order, Section: await c.GetSectionAsync(scope, cancellationToken), BlindSpot: (BlindSpot?)null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var name = NameOf(c);
                var why = explanations.Explain(ex, $"Building the digest's {name} section");
                return (c.Order, Section: (DigestSection?)null, BlindSpot: new BlindSpot(name, "digest section", why.Summary, why));
            }
        }));

        var sections = results.Where(r => r.Section is not null).Select(r => (r.Order, Section: r.Section!)).ToList();
        sections.Add((0, FindingsSection(findings.All(), scope)));
        return new DigestReport(
            scope,
            sections.OrderByDescending(s => s.Section.NeedsAttention).ThenBy(s => s.Order).Select(s => s.Section).ToList(),
            results.Select(r => r.BlindSpot).OfType<BlindSpot>().ToList(),
            time.GetUtcNow());
    }

    /// <summary>Findings opened in the period (most serious first) and how many are open in total, in the scope's environments.</summary>
    public static DigestSection FindingsSection(IReadOnlyList<Finding> all, DigestScope scope)
    {
        var names = scope.Environments.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var open = all.Where(f => f.Status == FindingStatus.Open && (f.EnvironmentName is null || names.Contains(f.EnvironmentName))).ToList();
        var opened = open.Where(f => f.FirstSeen >= scope.Since || f.Reopened && f.StatusChangedAt >= scope.Since)
            .OrderByDescending(f => f.Severity).ThenByDescending(f => f.LastSeen).ToList();
        return new DigestSection("Findings", "Alert")
        {
            Summary = $"{opened.Count} new or back, {open.Count} open in total",
            NeedsAttention = opened.Any(f => f.Severity >= Severity.Error),
            Href = "findings",
            Items = opened.Take(10).Select(f => new DigestItem(f.Severity, f.Title)
            {
                Detail = f.Reopened ? "came back" : null,
                Href = $"findings?key={Uri.EscapeDataString(f.Key)}",
                EnvironmentName = f.EnvironmentName,
                At = f.FirstSeen,
            }).ToList(),
        };
    }

    public static string NameOf(IDigestContributor contributor)
    {
        var name = contributor.GetType().Name;
        foreach (var suffix in new[] { "DigestContributor", "Digest" })
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length)
                return name[..^suffix.Length];
        }
        return name;
    }

    /// <summary>The digest as Markdown (Teams' cards and most chat tools render it).</summary>
    public static string ToMarkdown(DigestReport digest, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var since = TimeZoneInfo.ConvertTime(digest.Scope.Since, zone).ToString("ddd dd MMM HH:mm", CultureInfo.InvariantCulture);
        var md = new StringBuilder();
        md.AppendLine($"**Daily digest**: {since} to now ({string.Join(", ", digest.Scope.Environments.Select(e => e.Name))})");
        foreach (var section in digest.Sections)
        {
            md.AppendLine();
            md.AppendLine($"**{(section.NeedsAttention ? "⚠ " : "")}{section.Title}**: {section.Summary}");
            md.AppendLine();
            foreach (var item in section.Items.Take(8))
            {
                var env = item.EnvironmentName is { Length: > 0 } e ? $" [{e}]" : "";
                var detail = item.Detail is { Length: > 0 } d ? $" ({d})" : "";
                md.AppendLine($"- {Marker(item.Severity)} {item.Title}{env}{detail}");
            }
            if (section.Items.Count > 8)
                md.AppendLine($"- …and {section.Items.Count - 8} more");
        }
        if (digest.BlindSpots.Count > 0)
        {
            md.AppendLine();
            md.AppendLine($"_Missing: {string.Join("; ", digest.BlindSpots.Select(b => $"{b.Source}: {b.Reason}"))}_");
        }
        return md.ToString().TrimEnd();
    }

    private static string Marker(Severity severity) => severity switch
    {
        Severity.Critical or Severity.Error => "🔴",
        Severity.Warning => "🟠",
        _ => "•",
    };
}
