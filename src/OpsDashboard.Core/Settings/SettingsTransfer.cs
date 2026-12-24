using System.Text.Json;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Settings;

public sealed record ImportResult(AppSettings? Settings, IReadOnlyList<string> Errors)
{
    public bool Succeeded => Settings is not null;
}

/// <summary>Export/import of settings as JSON. Settings never contain secrets, so nothing needs stripping.</summary>
public static class SettingsTransfer
{
    private static readonly JsonSerializerOptions Indented = new(LocalDatabase.Json) { WriteIndented = true };

    public static string Export(AppSettings settings) => JsonSerializer.Serialize(settings, Indented);

    public static ImportResult Import(string json)
    {
        AppSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<AppSettings>(json, LocalDatabase.Json);
        }
        catch (JsonException ex)
        {
            return new ImportResult(null, [$"That isn't valid settings JSON: {ex.Message}"]);
        }

        if (settings is null)
            return new ImportResult(null, ["The text is empty."]);

        var errors = new List<string>();
        if (settings.Version > AppSettings.CurrentVersion)
            errors.Add($"These settings come from a newer version of the app (version {settings.Version}).");

        foreach (var env in settings.Environments.Where(e => string.IsNullOrWhiteSpace(e.Name)))
            errors.Add($"Environment {env.Id} has no name.");

        foreach (var duplicate in settings.Environments.GroupBy(e => e.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"More than one environment is called \"{duplicate.Key}\".");

        foreach (var duplicate in settings.Environments.GroupBy(e => e.Id).Where(g => g.Count() > 1))
            errors.Add($"More than one environment has the id {duplicate.Key}.");

        foreach (var env in settings.Environments)
        {
            foreach (var scope in env.Scopes.Where(s => string.IsNullOrWhiteSpace(s.Provider) || string.IsNullOrWhiteSpace(s.Kind) || string.IsNullOrWhiteSpace(s.Id)))
                errors.Add($"Environment \"{env.Name}\" has a scope with a missing provider, kind or id ({scope.Label}).");
        }

        if (settings.Services.Any(s => string.IsNullOrWhiteSpace(s.Name)))
            errors.Add("A service in the catalogue has no name.");

        return errors.Count == 0 ? new ImportResult(settings, []) : new ImportResult(null, errors);
    }
}
