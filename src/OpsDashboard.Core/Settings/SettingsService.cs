using System.Text.Json;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Settings;

public sealed class SettingsService
{
    private const string Key = "app";
    private readonly SettingsStore _store;
    private AppSettings _current;

    public SettingsService(SettingsStore store)
    {
        _store = store;
        _current = store.Get<AppSettings>(Key) ?? new AppSettings();
    }

    public event Action? Changed;

    /// <summary>Read-only view; edit a <see cref="Snapshot"/> and <see cref="Save"/> it, or use <see cref="Update"/>.</summary>
    public AppSettings Current => _current;

    public AppSettings Snapshot() => Clone(_current);

    public void Save(AppSettings settings)
    {
        var copy = Clone(settings);
        var known = copy.Environments.Select(e => e.Id).ToHashSet();
        copy.SelectedEnvironments.RemoveAll(id => !known.Contains(id));
        _store.Set(Key, copy);
        _current = copy;
        Changed?.Invoke();
    }

    public void Update(Action<AppSettings> change)
    {
        var copy = Snapshot();
        change(copy);
        Save(copy);
    }

    /// <summary>The environments picked in the header, or all of them if none are picked.</summary>
    public IReadOnlyList<EnvironmentDefinition> SelectedEnvironments()
    {
        var selected = _current.SelectedEnvironments.ToHashSet();
        var picked = _current.Environments.Where(e => selected.Contains(e.Id)).ToList();
        return picked.Count > 0 ? picked : _current.Environments;
    }

    public int RefreshInterval(string pageKey) => _current.RefreshIntervals.GetValueOrDefault(pageKey);

    /// <summary>A plugin's settings, or a new <typeparamref name="T"/> if it has none yet.</summary>
    public T Plugin<T>(string pluginId) where T : class, new() =>
        _current.Plugins.TryGetValue(pluginId, out var json) ? json.Deserialize<T>(LocalDatabase.Json) ?? new T() : new T();

    public void UpdatePlugin<T>(string pluginId, Action<T> change) where T : class, new()
    {
        var value = Plugin<T>(pluginId);
        change(value);
        Update(s => s.Plugins[pluginId] = JsonSerializer.SerializeToElement(value, LocalDatabase.Json));
    }

    private static AppSettings Clone(AppSettings settings) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, LocalDatabase.Json), LocalDatabase.Json)!;
}
