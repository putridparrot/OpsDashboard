using System.IO.Compression;
using System.Text.Json;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Snapshots;

/// <summary>Snapshots on this machine, compressed: the newest <see cref="KeepPerEnvironment"/> of each environment.</summary>
public sealed class SnapshotStore
{
    public const int KeepPerEnvironment = 60;
    private readonly LocalDatabase _db;

    public SnapshotStore(LocalDatabase db)
    {
        _db = db;
        _db.Execute("""
            CREATE TABLE IF NOT EXISTS snapshots (
                id TEXT PRIMARY KEY, environment_id TEXT NOT NULL, taken_at TEXT NOT NULL, summary TEXT NOT NULL, data BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_snapshots_environment ON snapshots (environment_id, taken_at);
            """);
    }

    public event Action? Changed;

    public void Add(Snapshot snapshot, SnapshotSummary summary)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(gzip, snapshot, LocalDatabase.Json);
        _db.Execute("INSERT INTO snapshots (id, environment_id, taken_at, summary, data) VALUES ($id, $env, $at, $summary, $data)",
            ("$id", snapshot.Id.ToString()), ("$env", snapshot.EnvironmentId.ToString()), ("$at", Key(snapshot.TakenAt)),
            ("$summary", JsonSerializer.Serialize(summary, LocalDatabase.Json)), ("$data", buffer.ToArray()));
        _db.Execute("""
            DELETE FROM snapshots WHERE environment_id = $env AND id NOT IN (
                SELECT id FROM snapshots WHERE environment_id = $env ORDER BY taken_at DESC LIMIT $keep)
            """, ("$env", snapshot.EnvironmentId.ToString()), ("$keep", KeepPerEnvironment));
        Changed?.Invoke();
    }

    /// <summary>One environment's snapshots, newest first.</summary>
    public IReadOnlyList<SnapshotSummary> List(Guid environmentId) =>
        _db.QueryStrings("SELECT summary FROM snapshots WHERE environment_id = $env ORDER BY taken_at DESC", ("$env", environmentId.ToString()))
            .Select(json => JsonSerializer.Deserialize<SnapshotSummary>(json, LocalDatabase.Json)!)
            .ToList();

    public Snapshot? Get(Guid id)
    {
        var data = _db.Query("SELECT data FROM snapshots WHERE id = $id", r => r.GetFieldValue<byte[]>(0), ("$id", id.ToString())).FirstOrDefault();
        if (data is null)
            return null;
        using var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Snapshot>(gzip, LocalDatabase.Json);
    }

    private static string Key(DateTimeOffset at) => at.UtcDateTime.ToString("O");
}

/// <summary>
/// Snapshot differences for the Timeline and "What changed?": one entry per snapshot that found any, so it doesn't repeat every
/// change the cloud's own change history already lists. Reads only what's stored here.
/// </summary>
public sealed class SnapshotChanges(SnapshotStore store) : IChangeFeed
{
    public string Name => "Environment snapshots";

    public Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        Task.FromResult(new ProviderResult<IReadOnlyList<ChangeEvent>>(
            store.List(environment.Id)
                .Where(s => s.TakenAt >= from && s.TakenAt <= to && s.Changes is { Total: > 0 })
                .Select(s => new ChangeEvent(s.TakenAt, ChangeKind.Change, $"{environment.Name} resources: {s.Changes}", Name)
                {
                    Detail = $"Some time since the snapshot of {s.Changes!.Since.ToLocalTime():ddd d MMM HH:mm}: {s.Changes.Examples}",
                    EnvironmentName = environment.Name,
                    Href = $"environments?env={Uri.EscapeDataString(environment.Name)}&to={s.Id}",
                })
                .ToList(), []));
}
