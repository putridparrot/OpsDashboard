using System.Text.Json;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Signals;

/// <summary>
/// The signals' history: one row per series, and one small row per point (keyed by the series' number, since this is
/// the app's largest table).
/// </summary>
public sealed class SignalStore
{
    private readonly LocalDatabase _db;

    public SignalStore(LocalDatabase db)
    {
        _db = db;
        _db.Execute("""
            CREATE TABLE IF NOT EXISTS signals (id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS signal_points (
                signal_id INTEGER NOT NULL, at INTEGER NOT NULL, value REAL NOT NULL,
                PRIMARY KEY (signal_id, at)) WITHOUT ROWID;
            """);
    }

    /// <summary>Adds one point, taken now, to each series; its limit, links and source are replaced by the latest ones.</summary>
    public void Append(IReadOnlyList<(SignalSeries Series, double Value)> values, DateTimeOffset at)
    {
        _db.ExecuteBatch(
            "INSERT INTO signals (key, json) VALUES ($key, $json) ON CONFLICT(key) DO UPDATE SET json = excluded.json",
            values.Select(v => new (string, object?)[] { ("$key", v.Series.Key), ("$json", JsonSerializer.Serialize(v.Series, LocalDatabase.Json)) }));
        _db.ExecuteBatch(
            "INSERT OR REPLACE INTO signal_points (signal_id, at, value) SELECT id, $at, $value FROM signals WHERE key = $key",
            values.Select(v => new (string, object?)[] { ("$key", v.Series.Key), ("$at", at.ToUnixTimeMilliseconds()), ("$value", v.Value) }));
    }

    /// <summary>
    /// Every series with its points since a time, plus the last point before it, so "the value at the start of the
    /// window" is known even if nothing was collected right then.
    /// </summary>
    public IReadOnlyList<SignalSeries> Load(DateTimeOffset since)
    {
        var from = ("$since", (object?)since.ToUnixTimeMilliseconds());
        var points = _db.Query("""
            SELECT s.id, p.at, p.value FROM signals s CROSS JOIN signal_points p ON p.signal_id = s.id AND p.at >= $since
            UNION ALL
            SELECT s.id, p.at, p.value FROM signals s CROSS JOIN signal_points p ON p.signal_id = s.id
                AND p.at = (SELECT max(q.at) FROM signal_points q WHERE q.signal_id = s.id AND q.at < $since)
            ORDER BY 1, 2
            """,
            r => (Id: r.GetInt64(0), Point: new SignalPoint(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)), r.GetDouble(2))), from)
            .ToLookup(x => x.Id, x => x.Point);
        return _db.Query("SELECT id, json FROM signals", r => (Id: r.GetInt64(0), Json: r.GetString(1)))
            .Where(s => points.Contains(s.Id))
            .Select(s => JsonSerializer.Deserialize<SignalSeries>(s.Json, LocalDatabase.Json)! with { Points = points[s.Id].ToList() })
            .ToList();
    }

    /// <summary>Drops points older than a time, and series left with none (things that no longer exist).</summary>
    public void Prune(DateTimeOffset before)
    {
        _db.Execute("DELETE FROM signal_points WHERE signal_id IN (SELECT id FROM signals) AND at < $before", ("$before", before.ToUnixTimeMilliseconds()));
        _db.Execute("DELETE FROM signals WHERE NOT EXISTS (SELECT 1 FROM signal_points p WHERE p.signal_id = signals.id)");
    }
}
