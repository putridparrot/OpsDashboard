using Microsoft.Extensions.Logging;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Monitoring;

/// <summary>Runs each background check when it's due, one at a time, and records the outcome.</summary>
public sealed class MonitorScheduler(
    IEnumerable<IMonitorTask> tasks,
    FindingService findings,
    CheckRunStore runs,
    BlindSpotHistory gaps,
    SettingsService settings,
    ExplanationEngine explanations,
    TimeProvider time,
    ILogger<MonitorScheduler> logger) : IAsyncDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _running = new(1, 1);
    private Task? _loop;

    public IReadOnlyList<IMonitorTask> Tasks { get; } = tasks.OrderBy(t => t.Name).ToList();

    public event Action? Changed;

    public IReadOnlyList<CheckRun> LatestRuns() => runs.All();

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    public async Task RunNowAsync(string checkId, CancellationToken cancellationToken)
    {
        if (Tasks.FirstOrDefault(t => t.Id == checkId) is { } task)
            await RunAsync(task, cancellationToken);
    }

    internal async Task<CheckRun> RunAsync(IMonitorTask task, CancellationToken cancellationToken)
    {
        await _running.WaitAsync(cancellationToken);
        var started = time.GetUtcNow();
        CheckRun run;
        try
        {
            var result = await task.RunAsync(new MonitorContext(settings.Current.Environments, started), cancellationToken);
            findings.ApplyCheckResult(task.Id, result.Findings, result.BlindSpots);
            run = new CheckRun(task.Id, task.Name, started, time.GetUtcNow() - started, true, result.Findings.Count, result.BlindSpots);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // A failed run proves nothing either way, so existing findings are left as they are.
            logger.LogWarning(ex, "Check {Check} failed", task.Id);
            run = new CheckRun(task.Id, task.Name, started, time.GetUtcNow() - started, false, 0, [])
            {
                Error = ex.Message,
                Explanation = explanations.Explain(ex, $"Running the \"{task.Name}\" check"),
            };
        }
        finally
        {
            _running.Release();
        }

        runs.Save(run);
        gaps.Record(run);
        Changed?.Invoke();
        return run;
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(Tick, time);
        do
        {
            var latest = runs.All().ToDictionary(r => r.CheckId);
            var now = time.GetUtcNow();
            foreach (var task in Tasks)
            {
                if (latest.TryGetValue(task.Id, out var last) && now - last.StartedAt < task.Interval)
                    continue;
                try
                {
                    await RunAsync(task, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
        while (await WaitAsync(timer, cancellationToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null)
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }
}
