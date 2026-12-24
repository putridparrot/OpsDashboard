using Microsoft.AspNetCore.Components;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Pages;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Plugins.Health;

/// <summary>
/// What the quiet-failure pages share: the cached result for the picked environments, refreshing in place, the search
/// box and the <c>env</c> and <c>q</c> query parameters findings link with.
/// </summary>
public abstract class HealthPageBase<T> : ComponentBase, IDisposable
{
    [Inject] protected PageCache Cache { get; set; } = default!;
    [Inject] protected SettingsService Settings { get; set; } = default!;
    [Inject] protected ExplanationEngine Explanations { get; set; } = default!;
    [Inject] protected TimeProvider Time { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "env")] public string? EnvParameter { get; set; }
    [SupplyParameterFromQuery(Name = "q")] public string? QueryParameter { get; set; }

    protected PageData<T> Data { get; private set; } = new();
    protected readonly CancellationTokenSource Leaving = new();

    /// <summary>Text in the search box.</summary>
    protected string? Text { get; set; }

    /// <summary>Only this environment's rows (from a finding's link), until cleared.</summary>
    protected string? OnlyEnvironment { get; set; }

    protected bool SettingsOpen { get; set; }

    protected abstract string PageKey { get; }

    /// <summary>What a failed refresh was doing, for its "Why?".</summary>
    protected abstract string Operation { get; }

    protected abstract Task<PageLoad<T>> LoadAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken);

    /// <summary>Extra parts of the cache key (e.g. the alert page's days).</summary>
    protected virtual string CacheKeyExtra => "";

    protected override async Task OnInitializedAsync()
    {
        Text = QueryParameter;
        OnlyEnvironment = EnvParameter;
        Settings.Changed += OnSettingsChanged;
        await LoadCachedAsync();
    }

    private string CacheKey() =>
        $"{PageKey}|{CacheKeyExtra}|" + string.Join(',', Settings.SelectedEnvironments().Select(e => $"{e.Id}:{string.Join(';', e.Scopes.Select(s => s.Id))}"));

    protected async Task LoadCachedAsync()
    {
        Data = Cache.Get<T>(CacheKey());
        if (!Data.HasValue && Settings.SelectedEnvironments().Count > 0)
            await RefreshAsync();
    }

    protected Task RefreshAsync()
    {
        var environments = Settings.SelectedEnvironments();
        return Data.RefreshAsync(ct => LoadAsync(environments, ct), ex => Explanations.Explain(ex, Operation), Time, Leaving.Token);
    }

    protected bool InEnvironment(string? environmentName) =>
        OnlyEnvironment is null || string.Equals(environmentName, OnlyEnvironment, StringComparison.OrdinalIgnoreCase);

    /// <summary>The search box's text is in one of the fields (or the box is empty).</summary>
    protected bool Matches(params string?[] fields)
    {
        var text = Text?.Trim();
        return string.IsNullOrEmpty(text) || fields.Any(f => f?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);
    }

    private void OnSettingsChanged() => InvokeAsync(async () =>
    {
        if (!ReferenceEquals(Data, Cache.Get<T>(CacheKey())))
            await LoadCachedAsync();
        StateHasChanged();
    });

    public virtual void Dispose()
    {
        Settings.Changed -= OnSettingsChanged;
        Leaving.Cancel();
        Leaving.Dispose();
        GC.SuppressFinalize(this);
    }
}
