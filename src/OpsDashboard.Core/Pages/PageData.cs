using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Pages;

public sealed record PageLoad<T>(T Value, IReadOnlyList<BlindSpot> BlindSpots);

public sealed record RefreshProblem(Explanation Explanation, DateTimeOffset At);

/// <summary>What the refresh bar needs to know about a page's data, whatever its type.</summary>
public interface IPageData
{
    bool HasValue { get; }
    bool IsRefreshing { get; }
    DateTimeOffset? UpdatedAt { get; }
    RefreshProblem? Problem { get; }
    IReadOnlyList<BlindSpot> BlindSpots { get; }
    event Action? Changed;
}

/// <summary>
/// A page's last result. A refresh replaces it in place; a failed refresh keeps the old value and records the
/// problem, so the page never blanks.
/// </summary>
public sealed class PageData<T> : IPageData
{
    private int _refreshing;

    public T? Value { get; private set; }
    public bool HasValue { get; private set; }
    public bool IsRefreshing => Volatile.Read(ref _refreshing) == 1;
    public DateTimeOffset? UpdatedAt { get; private set; }
    public RefreshProblem? Problem { get; private set; }
    public IReadOnlyList<BlindSpot> BlindSpots { get; private set; } = [];

    public event Action? Changed;

    /// <summary>
    /// Shows part of a result while its refresh is still running (e.g. the clusters read so far). The refresh's own
    /// result replaces it when done; "Updated…" only changes then.
    /// </summary>
    public void ShowPartial(PageLoad<T> partial)
    {
        Value = partial.Value;
        HasValue = true;
        BlindSpots = partial.BlindSpots;
        Changed?.Invoke();
    }

    /// <returns>False if a refresh was already running, so this one was skipped.</returns>
    public async Task<bool> RefreshAsync(
        Func<CancellationToken, Task<PageLoad<T>>> load,
        Func<Exception, Explanation> explain,
        TimeProvider time,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0)
            return false;

        Changed?.Invoke();
        try
        {
            // Off the UI thread: in the desktop hosts Blazor shares the window's thread, so a load's own work (parsing,
            // analysing, saving) would otherwise freeze the window. Only the result comes back to it.
            var result = await Task.Run(() => load(cancellationToken), cancellationToken);
            Value = result.Value;
            HasValue = true;
            BlindSpots = result.BlindSpots;
            UpdatedAt = time.GetUtcNow();
            Problem = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Navigated away: keep whatever was there.
        }
        catch (Exception ex)
        {
            Problem = new RefreshProblem(explain(ex), time.GetUtcNow());
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
            Changed?.Invoke();
        }
        return true;
    }
}
