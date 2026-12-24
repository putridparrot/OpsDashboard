using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.App;

/// <summary>
/// Keeps the host's status (tray icon) current and notifies when a new serious finding opens. Findings held back by
/// planned work don't count until their hold ends, so a timer looks again each minute.
/// </summary>
public sealed class ProblemNotifier(FindingService findings, SettingsService settings, IDesktopHost host) : IDisposable
{
    private static readonly TimeSpan Recheck = TimeSpan.FromMinutes(1);
    private readonly Lock _gate = new();
    private HashSet<string> _open = [];
    private Timer? _timer;

    public void Start()
    {
        var open = findings.Alerting();
        _open = open.Select(f => f.Key).ToHashSet();
        host.ShowStatus(FindingAlerts.Status(open));
        findings.Changed += OnChanged;
        _timer = new Timer(_ => OnChanged(), null, Recheck, Recheck);
    }

    private void OnChanged()
    {
        var open = findings.Alerting();
        IReadOnlyList<Core.Model.Finding> fresh;
        lock (_gate)
        {
            fresh = FindingAlerts.NewlyOpened(_open, open);
            _open = open.Select(f => f.Key).ToHashSet();
        }

        host.ShowStatus(FindingAlerts.Status(open));
        if (fresh.Count == 0 || !settings.Current.Desktop.NotifyNewProblems)
            return;

        host.Notify(
            fresh.Count == 1 ? $"{fresh[0].Severity}: {fresh[0].Title}" : $"{fresh.Count} new problems",
            fresh.Count == 1 ? fresh[0].Detail : string.Join("\n", fresh.Take(3).Select(f => f.Title)));
    }

    public void Dispose()
    {
        findings.Changed -= OnChanged;
        _timer?.Dispose();
    }
}
