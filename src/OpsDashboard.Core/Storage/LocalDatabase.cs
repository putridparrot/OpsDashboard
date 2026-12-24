using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace OpsDashboard.Core.Storage;

/// <summary>
/// The app's own local data (settings, findings, check history) in one SQLite file. Single user, low volume,
/// so one shared connection guarded by a lock is enough.
/// </summary>
public sealed class LocalDatabase : IDisposable
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
    };

    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();

    public LocalDatabase(string connectionString)
    {
        _connection = new SqliteConnection(connectionString);
        _connection.Open();
        Execute("""
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS findings (key TEXT PRIMARY KEY, check_id TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_findings_check ON findings (check_id);
            CREATE TABLE IF NOT EXISTS check_runs (check_id TEXT PRIMARY KEY, json TEXT NOT NULL);
            """);
    }

    public static string DefaultPath()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpsDashboard");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, "opsdashboard.db");
    }

    public static LocalDatabase OpenFile(string path) => new($"Data Source={path}");

    public static LocalDatabase InMemory() => new("Data Source=:memory:");

    public void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = Create(sql, parameters);
            command.ExecuteNonQuery();
        }
    }

    public void ExecuteBatch(string sql, IEnumerable<(string Name, object? Value)[]> rows)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            foreach (var parameters in rows)
            {
                using var command = Create(sql, parameters);
                command.Transaction = transaction;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public List<string> QueryStrings(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = Create(sql, parameters);
            using var reader = command.ExecuteReader();
            var values = new List<string>();
            while (reader.Read())
                values.Add(reader.GetString(0));
            return values;
        }
    }

    public List<(string First, string Second)> QueryPairs(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = Create(sql, parameters);
            using var reader = command.ExecuteReader();
            var values = new List<(string, string)>();
            while (reader.Read())
                values.Add((reader.GetString(0), reader.GetString(1)));
            return values;
        }
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = Create(sql, parameters);
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read())
                rows.Add(read(reader));
            return rows;
        }
    }

    public void Dispose() => _connection.Dispose();

    private SqliteCommand Create(string sql, (string Name, object? Value)[] parameters)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
