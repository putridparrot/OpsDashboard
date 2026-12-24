using System.Text;
using System.Text.Json;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Data;

/// <summary>A storage account with files in containers.</summary>
/// <param name="Endpoint">e.g. "https://stprod.blob.core.windows.net/".</param>
public sealed record StorageAccountInfo(string Provider, string Id, string Name, string Endpoint)
{
    public string EnvironmentName { get; init; } = "";
}

public sealed record BlobItem(string Name, long Size, DateTimeOffset? LastModified, string ContentType)
{
    /// <summary>The part after the last "/" (the file name).</summary>
    public string FileName => Name[(Name.TrimEnd('/').LastIndexOf('/') + 1)..];
}

/// <summary>One level of a container: the folders (prefixes) and files under a prefix.</summary>
/// <param name="Truncated">There are more than fit in one page.</param>
public sealed record BlobListing(IReadOnlyList<string> Folders, IReadOnlyList<BlobItem> Blobs, bool Truncated);

/// <param name="Complete">Every file under the prefix was looked at. When false there may be a newer one.</param>
public sealed record NewestBlob(BlobItem? Item, int Looked, bool Complete);

/// <summary>Reads storage accounts: containers, folders and files. Read-only.</summary>
public interface IBlobProvider
{
    string Provider { get; }

    string SourceName { get; }

    Task<ProviderResult<IReadOnlyList<StorageAccountInfo>>> ListAccountsAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ListContainersAsync(StorageAccountInfo account, CancellationToken cancellationToken);

    Task<BlobListing> ListAsync(StorageAccountInfo account, string container, string prefix, CancellationToken cancellationToken);

    /// <summary>The first <paramref name="maxBytes"/> of a file.</summary>
    Task<byte[]> ReadStartAsync(StorageAccountInfo account, string container, string name, int maxBytes, CancellationToken cancellationToken);

    Task DownloadAsync(StorageAccountInfo account, string container, string name, Stream destination, CancellationToken cancellationToken);

    /// <summary>The newest file anywhere under the prefix.</summary>
    Task<NewestBlob> NewestAsync(StorageAccountInfo account, string container, string prefix, CancellationToken cancellationToken);
}

/// <summary>"A new file should appear under this folder at least every N hours." Kept with the settings, so it's exported with them.</summary>
public sealed class BlobWatch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Environment { get; set; } = "";
    public string Account { get; set; } = "";
    public string Container { get; set; } = "";
    public string Prefix { get; set; } = "";
    public double MaxAgeHours { get; set; } = 24;

    [System.Text.Json.Serialization.JsonIgnore]
    public string Path => $"{Account}/{Container}/{Prefix}";
}

/// <param name="Problem">Why it couldn't be checked.</param>
public sealed record BlobWatchResult(BlobWatch Watch, NewestBlob? Newest, Explanation? Problem = null)
{
    public TimeSpan? Age(DateTimeOffset now) => Newest?.Item?.LastModified is { } at ? now - at : null;
}

/// <summary>Judges watched folders and prepares previews. Pure, so it's unit tested.</summary>
public static class BlobRules
{
    private static readonly string[] TextExtensions =
        [".txt", ".json", ".jsonl", ".csv", ".log", ".xml", ".yaml", ".yml", ".md", ".ndjson", ".tsv", ".html", ".config", ".ini", ".sql"];

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>What's wrong with a watched folder: empty or overdue. Null when it's fine or couldn't be checked.</summary>
    public static (Severity Severity, string Title, string Detail)? Evaluate(BlobWatchResult result, DateTimeOffset now)
    {
        var watch = result.Watch;
        if (result.Newest is not { } newest)
            return null;
        var partial = newest.Complete ? "" : $" Only the first {newest.Looked:N0} files (by name) were looked at, so there may be a newer one: watch a narrower folder.";
        if (newest.Item is null)
            return (Severity.Error, $"No files for '{watch.Name}'", $"Nothing under {watch.Path}.{partial}");
        if (result.Age(now) is not { } age || age.TotalHours <= watch.MaxAgeHours)
            return null;
        return (age.TotalHours > watch.MaxAgeHours * 2 && newest.Complete ? Severity.Error : Severity.Warning,
            $"No new file for '{watch.Name}' in {Span(age)}",
            $"The newest under {watch.Path} is {newest.Item.Name} ({newest.Item.LastModified:yyyy-MM-dd HH:mm} UTC); one is expected at least every {watch.MaxAgeHours:0.#} hours. Has the job that writes it stopped?{partial}");
    }

    /// <summary>It looks like text, so it can be previewed.</summary>
    public static bool IsText(string name, string contentType) =>
        contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) && !contentType.Contains("officedocument", StringComparison.OrdinalIgnoreCase)
        || TextExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>Text for a preview: a whole JSON file is laid out; anything else is shown as it is.</summary>
    public static string Preview(byte[] bytes, string name)
    {
        var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return text;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(doc.RootElement, Indented);
        }
        catch (JsonException)
        {
            return text; // cut off, or not quite JSON
        }
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KB",
        _ => $"{bytes} bytes",
    };

    public static string Span(TimeSpan age) => age.TotalHours >= 48 ? $"{age.TotalDays:0.#} days" : $"{age.TotalHours:0.#} hours";
}

/// <summary>Saves files to your Downloads folder, never over an existing one.</summary>
public static class DownloadsFolder
{
    private static readonly HashSet<string> Reserved = new(["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })], StringComparer.OrdinalIgnoreCase);

    public static string Default => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>A safe local file name for a cloud one.</summary>
    public static string SafeName(string name)
    {
        var last = name.TrimEnd('/', '\\').Split('/', '\\')[^1];
        var safe = string.Concat(last.Select(c => c < 32 || "<>:\"|?*".Contains(c) ? '_' : c)).Trim().TrimEnd('.', ' ');
        if (safe.Length == 0)
            return "download";
        if (safe.Length > 150)
            safe = safe[..100] + System.IO.Path.GetExtension(safe) is { Length: <= 150 } shorter ? shorter : safe[..100];
        return Reserved.Contains(safe.Split('.')[0]) ? "_" + safe : safe;
    }

    /// <summary>Writes to a new file. A download that fails or is cancelled leaves nothing behind.</summary>
    /// <returns>The file's full path.</returns>
    public static async Task<string> SaveAsync(string folder, string name, Func<Stream, Task> write)
    {
        Directory.CreateDirectory(folder);
        var safe = SafeName(name);
        var (stem, extension) = (System.IO.Path.GetFileNameWithoutExtension(safe), System.IO.Path.GetExtension(safe));
        for (var i = 1; ; i++)
        {
            var path = System.IO.Path.Combine(folder, i == 1 ? safe : $"{stem} ({i}){extension}");
            FileStream file;
            try
            {
                file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (File.Exists(path) && i < 1000)
            {
                continue;
            }
            try
            {
                await using (file)
                    await write(file);
                return path;
            }
            catch
            {
                File.Delete(path); // ours: it didn't exist before
                throw;
            }
        }
    }
}
