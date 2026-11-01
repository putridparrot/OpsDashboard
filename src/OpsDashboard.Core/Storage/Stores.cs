using System.Text.Json;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;

namespace OpsDashboard.Core.Storage;

public sealed class SettingsStore(LocalDatabase db)
{
    public T? Get<T>(string key) =>
        db.QueryStrings("SELECT json FROM settings WHERE key = $key", ("$key", key)) is [var json]
            ? JsonSerializer.Deserialize<T>(json, LocalDatabase.Json)
            : default;

    public void Set<T>(string key, T value) =>
        db.Execute("INSERT INTO settings (key, json) VALUES ($key, $json) ON CONFLICT(key) DO UPDATE SET json = excluded.json",
            ("$key", key), ("$json", JsonSerializer.Serialize(value, LocalDatabase.Json)));
}

public sealed class FindingStore(LocalDatabase db)
{
    public IReadOnlyList<Finding> All() => Read("SELECT json FROM findings");

    public IReadOnlyList<Finding> ForCheck(string checkId) =>
        Read("SELECT json FROM findings WHERE check_id = $check", ("$check", checkId));

    public Finding? Get(string key) => Read("SELECT json FROM findings WHERE key = $key", ("$key", key)).FirstOrDefault();

    public void Save(IEnumerable<Finding> findings) =>
        db.ExecuteBatch(
            "INSERT INTO findings (key, check_id, json) VALUES ($key, $check, $json) ON CONFLICT(key) DO UPDATE SET json = excluded.json",
            findings.Select(f => new (string, object?)[]
            {
                ("$key", f.Key), ("$check", f.CheckId), ("$json", JsonSerializer.Serialize(f, LocalDatabase.Json)),
            }));

    private List<Finding> Read(string sql, params (string, object?)[] parameters) =>
        db.QueryStrings(sql, parameters).Select(json => JsonSerializer.Deserialize<Finding>(json, LocalDatabase.Json)!).ToList();
}

/// <summary>Keeps the latest run of each background check.</summary>
public sealed class CheckRunStore(LocalDatabase db)
{
    public IReadOnlyList<CheckRun> All() =>
        db.QueryStrings("SELECT json FROM check_runs")
            .Select(json => JsonSerializer.Deserialize<CheckRun>(json, LocalDatabase.Json)!)
            .ToList();

    public void Save(CheckRun run) =>
        db.Execute("INSERT INTO check_runs (check_id, json) VALUES ($check, $json) ON CONFLICT(check_id) DO UPDATE SET json = excluded.json",
            ("$check", run.CheckId), ("$json", JsonSerializer.Serialize(run, LocalDatabase.Json)));
}
