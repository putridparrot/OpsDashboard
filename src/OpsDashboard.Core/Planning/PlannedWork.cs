using OpsDashboard.Core.Model;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Planning;

/// <summary>
/// Planned work (a release window, maintenance on one environment…) during which new findings are held back: recorded,
/// but no notification and no tray alert until it ends, so the people doing the work aren't alerted about its expected
/// blips. Anything still happening afterwards alerts as normal.
/// </summary>
public sealed record PlannedWork
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public string Title { get; init; } = "";

    /// <summary>Environment names it covers; empty means all.</summary>
    public IReadOnlyList<string> Environments { get; init; } = [];

    public DateTimeOffset Start { get; init; }

    public DateTimeOffset End { get; init; }

    /// <summary>Critical findings still alert: a real outage during the work shouldn't wait.</summary>
    public bool LetCriticalThrough { get; init; } = true;

    public string? Note { get; init; }

    public bool IsActive(DateTimeOffset now) => Start <= now && now < End;

    public bool Covers(string? environment) =>
        Environments.Count == 0 || environment is not null && Environments.Contains(environment, StringComparer.OrdinalIgnoreCase);

    public string Where => Environments.Count == 0 ? "all environments" : string.Join(", ", Environments);
}

public static class PlannedWorkRules
{
    /// <summary>How long after planned work ends a held finding stays held, so things can settle.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The planned work that holds back a finding raised now, if any (the one ending last). A finding with no
    /// environment is only held by work covering every environment.
    /// </summary>
    public static PlannedWork? Holding(IEnumerable<PlannedWork> work, string? environment, Severity severity, DateTimeOffset now) =>
        work.Where(w => w.IsActive(now))
            .Where(w => !(w.LetCriticalThrough && severity >= Severity.Critical))
            .Where(w => w.Covers(environment))
            .OrderByDescending(w => w.End)
            .FirstOrDefault();

    /// <summary>Problems with the planned work as entered, or none.</summary>
    public static IReadOnlyList<string> Validate(PlannedWork work)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(work.Title))
            errors.Add("Give it a title, e.g. \"Release 4.2\".");
        if (work.End <= work.Start)
            errors.Add("It must end after it starts.");
        else if (work.End - work.Start > TimeSpan.FromDays(7))
            errors.Add("Planned work can last at most 7 days; anything longer would hide real problems.");
        return errors;
    }
}

/// <summary>Planned work, kept on this machine for 30 days after it ends (it shows on the Timeline).</summary>
public sealed class PlannedWorkService(DocumentStore store, TimeProvider time)
{
    private const string Collection = "planned-work";
    private static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    public event Action? Changed;

    public IReadOnlyList<PlannedWork> All() => store.All<PlannedWork>(Collection).OrderByDescending(w => w.Start).ToList();

    public IReadOnlyList<PlannedWork> Active()
    {
        var now = time.GetUtcNow();
        return All().Where(w => w.IsActive(now)).ToList();
    }

    /// <summary>Active or starting later.</summary>
    public IReadOnlyList<PlannedWork> Current()
    {
        var now = time.GetUtcNow();
        return All().Where(w => w.End > now).OrderBy(w => w.Start).ToList();
    }

    public IReadOnlyList<string> Save(PlannedWork work)
    {
        var errors = PlannedWorkRules.Validate(work);
        if (errors.Count > 0)
            return errors;

        store.Set(Collection, work.Id.ToString("N"), work with { Title = work.Title.Trim() });
        var now = time.GetUtcNow();
        foreach (var old in All().Where(w => now - w.End > Keep))
            store.Delete(Collection, old.Id.ToString("N"));
        Changed?.Invoke();
        return [];
    }

    /// <summary>Ends planned work now; it stays on the Timeline.</summary>
    public void End(Guid id)
    {
        if (store.Get<PlannedWork>(Collection, id.ToString("N")) is not { } work)
            return;
        var now = time.GetUtcNow();
        store.Set(Collection, id.ToString("N"), work with { End = now < work.Start ? work.Start.AddSeconds(1) : now });
        Changed?.Invoke();
    }

    public void Delete(Guid id)
    {
        store.Delete(Collection, id.ToString("N"));
        Changed?.Invoke();
    }
}
