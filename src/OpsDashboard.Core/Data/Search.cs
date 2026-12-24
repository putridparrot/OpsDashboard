using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Queries;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Data;

/// <summary>A search service (Azure AI Search) in one of your environments.</summary>
/// <param name="Host">Its host name, e.g. "srch-prod.search.windows.net".</param>
public sealed record SearchServiceInfo(string Provider, string Id, string Name, string Host)
{
    public string EnvironmentName { get; init; } = "";
    public string? Group { get; init; }
}

public sealed record IndexStats(string Name, long Documents, long StorageBytes);

/// <param name="QuotaBytes">Null when the service has no limit.</param>
public sealed record SearchStorage(long UsedBytes, long? QuotaBytes);

/// <summary>An indexer and how its last run went.</summary>
public sealed record IndexerStatus(string Name, string TargetIndex)
{
    /// <summary>The indexer itself: "running" normally, "error" when it's broken.</summary>
    public string Status { get; init; } = "";

    /// <summary>The last run: success, transientFailure, persistentFailure, inProgress or reset. Empty if it never ran.</summary>
    public string LastResult { get; init; } = "";
    public DateTimeOffset? LastStart { get; init; }
    public DateTimeOffset? LastEnd { get; init; }
    public long ItemsProcessed { get; init; }
    public long ItemsFailed { get; init; }
    public string? ErrorMessage { get; init; }

    /// <summary>The first failed items of the last run.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];
    public int WarningCount { get; init; }

    /// <summary>The first warnings of the last run, e.g. a truncated document or a skipped field.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record SearchResult(long? Count, QueryResult Documents);

/// <summary>Reads search services: indexes, indexers, storage and documents. Read-only.</summary>
public interface ISearchProvider
{
    string Provider { get; }

    string SourceName { get; }

    Task<ProviderResult<IReadOnlyList<SearchServiceInfo>>> ListServicesAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);

    Task<IReadOnlyList<IndexStats>> GetIndexesAsync(SearchServiceInfo service, CancellationToken cancellationToken);

    Task<IReadOnlyList<IndexerStatus>> GetIndexersAsync(SearchServiceInfo service, CancellationToken cancellationToken);

    Task<SearchStorage> GetStorageAsync(SearchServiceInfo service, CancellationToken cancellationToken);

    /// <summary>Searches an index's documents with a request body from <see cref="SearchRules.Body"/>.</summary>
    Task<SearchResult> SearchAsync(SearchServiceInfo service, string index, JsonObject body, CancellationToken cancellationToken);
}

/// <summary>What may be used when a search service refuses your sign-in.</summary>
public enum SearchKeyUse
{
    /// <summary>Your sign-in only.</summary>
    None = 0,

    /// <summary>The service's query key, which can search documents and nothing else.</summary>
    QueryKeys,

    /// <summary>The service's admin key. It could change the service; this app only ever reads with it.</summary>
    AdminKeys,
}

/// <summary>
/// Whether search keys may be used: off until you turn it on. Kept on this machine and never exported, so importing someone's
/// settings can't turn it on. The keys themselves are never stored.
/// </summary>
public sealed class SearchKeyPolicy(DocumentStore store)
{
    private const string Collection = "search-access";
    private const string Key = "keys";
    private sealed record Choice(SearchKeyUse Use);
    private SearchKeyUse? _use;

    public event Action? Changed;

    public SearchKeyUse Use
    {
        get => _use ??= store.Get<Choice>(Collection, Key)?.Use ?? SearchKeyUse.None;
        set
        {
            store.Set(Collection, Key, new Choice(value));
            _use = value;
            Changed?.Invoke();
        }
    }
}

public enum SearchAlertCondition
{
    CountAbove,
    CountBelow,

    /// <summary>The newest document (by a date field) is older than the threshold in hours: data stopped arriving.</summary>
    NewestOlderThanHours,
}

public sealed class SearchAlertRule
{
    public SearchAlertCondition Condition { get; set; } = SearchAlertCondition.CountBelow;
    public double Threshold { get; set; } = 1;

    /// <summary>The date field to check, for <see cref="SearchAlertCondition.NewestOlderThanHours"/>.</summary>
    public string? DateField { get; set; }
    public Severity Severity { get; set; } = Severity.Warning;
}

/// <summary>A saved search of an index. Kept with the settings, so it's exported with them.</summary>
public sealed class SavedSearchQuery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Environment { get; set; } = "";
    public string Service { get; set; } = "";
    public string Index { get; set; } = "";
    public string Search { get; set; } = "*";
    public string? Filter { get; set; }
    public string? Select { get; set; }
    public string? OrderBy { get; set; }
    public int Top { get; set; } = 50;

    /// <summary>The raw request body, for what the form can't express (facets, vectors…). When set, the form's fields are ignored.</summary>
    public string? Json { get; set; }

    public SearchAlertRule? Alert { get; set; }

    public SavedSearchQuery Copy() => JsonSerializer.Deserialize<SavedSearchQuery>(JsonSerializer.Serialize(this))!;
}

/// <summary>Builds search requests and judges indexers and saved searches. Pure, so it's unit tested.</summary>
public static class SearchRules
{
    private static readonly string[] FormFields = ["search", "filter", "select", "orderby", "top", "count"];
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>The request body for a query: its JSON as written, or one built from the form's fields.</summary>
    /// <exception cref="FormatException">The query's JSON isn't valid.</exception>
    public static JsonObject Body(SavedSearchQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.Json))
        {
            var body = new JsonObject
            {
                ["search"] = string.IsNullOrWhiteSpace(query.Search) ? "*" : query.Search,
                ["count"] = true,
                ["top"] = Math.Clamp(query.Top, 1, 1000),
            };
            if (!string.IsNullOrWhiteSpace(query.Filter))
                body["filter"] = query.Filter;
            if (!string.IsNullOrWhiteSpace(query.Select))
                body["select"] = query.Select;
            if (!string.IsNullOrWhiteSpace(query.OrderBy))
                body["orderby"] = query.OrderBy;
            return body;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(query.Json);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"The JSON isn't valid: {ex.Message}", ex);
        }
        if (node is not JsonObject json)
            throw new FormatException("The JSON must be an object, e.g. { \"search\": \"*\", \"top\": 10 }.");
        // Alerts on counts need the total, so ask for it unless the query says otherwise.
        if (!json.ContainsKey("count"))
            json["count"] = true;
        return json;
    }

    /// <summary>
    /// The request a saved query's alert needs: only the count, or only the newest date, so few documents are read and
    /// "newest" doesn't depend on how the query happens to be sorted. A JSON query is sent as written.
    /// </summary>
    public static JsonObject AlertBody(SavedSearchQuery query)
    {
        var body = Body(query);
        if (!string.IsNullOrWhiteSpace(query.Json) || query.Alert is not { } alert)
            return body;
        body["top"] = 1;
        if (alert.Condition == SearchAlertCondition.NewestOlderThanHours && !string.IsNullOrWhiteSpace(alert.DateField))
        {
            body["select"] = alert.DateField.Trim();
            body["orderby"] = $"{alert.DateField.Trim()} desc";
        }
        return body;
    }

    /// <summary>The form's query as JSON, to start editing from.</summary>
    public static string ToJson(SavedSearchQuery query)
    {
        var form = query.Copy();
        form.Json = null;
        return Body(form).ToJsonString(Indented);
    }

    /// <summary>
    /// Copies a JSON query back into the form's fields. Fails, changing nothing, when the JSON uses anything the form can't
    /// show, so switching back never drops part of a query.
    /// </summary>
    /// <returns>The problem, or null when it worked.</returns>
    public static string? FromJson(SavedSearchQuery query)
    {
        JsonObject json;
        try
        {
            json = Body(query);
        }
        catch (FormatException ex)
        {
            return ex.Message;
        }
        var extra = json.Select(p => p.Key).Where(k => !FormFields.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        if (extra.Count > 0)
            return $"The form can't show {string.Join(", ", extra)}. Keep using JSON, or remove them first.";
        string? Text(string name) => json.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value?.ToString();
        query.Search = Text("search") ?? "*";
        query.Filter = Text("filter");
        query.Select = Text("select");
        query.OrderBy = Text("orderby");
        query.Top = int.TryParse(Text("top"), out var top) ? top : 50;
        query.Json = null;
        return null;
    }

    /// <summary>One failed item or warning of an indexer run: "key: message [where] details", leaving out what's empty.</summary>
    public static string ItemText(string key, string message, string name, string details) =>
        string.Join(" ", new[]
        {
            $"{key}: {message}".Trim(' ', ':'),
            name.Length > 0 ? $"[{name}]" : "",
            details != message ? details : "",
        }.Where(s => s.Length > 0));

    /// <summary>What's wrong with an indexer: broken, a failed last run, or items that failed. Null when it's fine.</summary>
    public static (Severity Severity, string Title)? Evaluate(IndexerStatus indexer)
    {
        if (indexer.Status.Equals("error", StringComparison.OrdinalIgnoreCase))
            return (Severity.Error, $"Indexer {indexer.Name} is in error");
        return indexer.LastResult switch
        {
            "persistentFailure" => (Severity.Error, $"Indexer {indexer.Name}: the last run failed and won't retry by itself"),
            "transientFailure" => (Severity.Warning, $"Indexer {indexer.Name}: the last run failed"),
            _ when indexer.ItemsFailed > 0 => (Severity.Warning, $"Indexer {indexer.Name}: {indexer.ItemsFailed:N0} item{(indexer.ItemsFailed == 1 ? "" : "s")} failed in the last run"),
            _ => null,
        };
    }

    /// <summary>An indexer's problems as error text the likely-cause rules read: its error, failed items, warnings and the service's host.</summary>
    public static string IndexerText(IndexerStatus indexer, SearchServiceInfo service)
    {
        var lines = new List<string> { $"Indexer {indexer.Name} → {indexer.TargetIndex}: status {indexer.Status}, last run {(indexer.LastResult.Length > 0 ? indexer.LastResult : "never")}." };
        if (indexer.ErrorMessage is { Length: > 0 } error)
            lines.Add(error);
        if (indexer.Errors.Count > 0)
        {
            lines.Add($"Failed items ({indexer.ItemsFailed:N0}):");
            lines.AddRange(indexer.Errors.Select(e => "  " + e));
        }
        if (indexer.Warnings.Count > 0)
        {
            lines.Add($"Warnings ({indexer.WarningCount:N0}):");
            lines.AddRange(indexer.Warnings.Select(w => "  " + w));
        }
        lines.Add($"Search service: {service.Host}");
        return string.Join("\n", lines);
    }

    /// <summary>Whether a saved query's alert fires, and why.</summary>
    public static (bool Fired, string Reason) Evaluate(SearchAlertRule rule, SearchResult result, DateTimeOffset now)
    {
        var count = result.Count ?? result.Documents.Rows.Count;
        if (rule.Condition != SearchAlertCondition.NewestOlderThanHours)
        {
            var above = rule.Condition == SearchAlertCondition.CountAbove;
            return (above ? count > rule.Threshold : count < rule.Threshold, $"{count:N0} document{(count == 1 ? "" : "s")} (alert {(above ? "above" : "below")} {rule.Threshold:N0})");
        }
        if (result.Documents.Rows.Count == 0)
            return (true, "Nothing matches, so nothing has arrived");
        var index = result.Documents.Columns.ToList().FindIndex(c => c.Equals(rule.DateField?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return (true, $"The date field '{rule.DateField}' isn't in the results: check its name, and that the query selects it");
        if (result.Documents.Rows.Select(r => AsDate(r[index])).Max() is not { } newest)
            return (true, $"No document has a date in '{rule.DateField}'");
        var age = now - newest;
        return (age.TotalHours > rule.Threshold, $"Newest document is {BlobRules.Span(age)} old (alert after {rule.Threshold:0.#} hours)");
    }

    /// <summary>Documents as a result grid: a column per field, in the order they first appear.</summary>
    public static QueryResult ToResult(IReadOnlyList<JsonElement> documents, TimeSpan duration)
    {
        var columns = documents.SelectMany(d => d.EnumerateObject().Select(p => p.Name)).Where(n => !n.StartsWith("@search.", StringComparison.Ordinal)).Distinct().ToList();
        var rows = documents.Select(d => (IReadOnlyList<string?>)columns.Select(c => d.TryGetProperty(c, out var v) ? Cell(v) : null).ToList()).ToList();
        return new QueryResult(columns, rows, false, duration);
    }

    private static string? Cell(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => v.GetString(),
        // An embedding or a long list would swamp the grid.
        _ => v.GetRawText() is { Length: > 500 } raw ? raw[..500] + "…" : v.GetRawText(),
    };

    private static DateTimeOffset? AsDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
