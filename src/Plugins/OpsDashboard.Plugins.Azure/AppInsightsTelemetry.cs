using System.Globalization;
using System.Text.Json;
using OpsDashboard.Core.Releases;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Plugins.Azure;

/// <summary>One row of a Logs query result, values as the SDK returned them (string, long, double, bool, DateTimeOffset, BinaryData…).</summary>
internal sealed class LogRow(IReadOnlyDictionary<string, object?> values)
{
    public object? this[string column] => values.GetValueOrDefault(column) is { } v and not DBNull ? v : null;

    public string Str(string column) => this[column] switch
    {
        null => "",
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        var v => v.ToString() ?? "",
    };

    public long Long(string column) => this[column] switch
    {
        null => 0,
        long l => l,
        int i => i,
        double d => (long)d,
        decimal m => (long)m,
        var v => double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (long)d : 0,
    };

    public double Double(string column) => this[column] switch
    {
        null => 0,
        double d => d,
        long l => l,
        int i => i,
        decimal m => (double)m,
        var v => double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0,
    };

    public bool? Bool(string column) => this[column] switch
    {
        null => null,
        bool b => b,
        string s when bool.TryParse(s, out var b) => b,
        string s when long.TryParse(s, out var n) => n != 0,
        long n => n != 0,
        int n => n != 0,
        _ => null,
    };

    public DateTimeOffset Time(string column) => this[column] switch
    {
        DateTimeOffset d => d,
        DateTime d => new DateTimeOffset(DateTime.SpecifyKind(d, d.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : d.Kind)),
        string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) => d,
        _ => default,
    };

    /// <summary>KQL dynamic arrays come back as BinaryData, a JsonElement or JSON text depending on the client.</summary>
    public IReadOnlyList<JsonElement> Array(string column)
    {
        var json = this[column] switch
        {
            BinaryData b => b.ToString(),
            JsonElement e => e.GetRawText(),
            string s => s,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList() : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public IReadOnlyList<string> Strings(string column) =>
        Array(column).Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText()).Where(s => s.Length > 0).ToList();
}

/// <summary>The query filter that finds other occurrences of the same failure.</summary>
internal sealed record FailureSignature(string Table, string Filter, string Description);

/// <summary>
/// The Application Insights (KQL) side of <see cref="ITelemetryProvider"/>: the queries, and turning their rows into the
/// core's records. Pure, so it is unit tested; <see cref="AzureTelemetry"/> runs the queries.
/// </summary>
internal static class AppInsightsTelemetry
{
    public const string SourceName = "Application Insights";

    // ---- Issues ----

    public const string IssuesQuery = """
        let series = exceptions
            | where timestamp > ago(7d)
            | make-series n = count() default = 0 on timestamp from bin(ago(7d), 6h) to now() step 6h by problemId
            | project problemId, trend = n;
        exceptions
        | where timestamp > ago(14d)
        | summarize total = count(), last24h = countif(timestamp > ago(1d)), prev24h = countif(timestamp between (ago(2d) .. ago(1d))),
                    users = dcount(coalesce(user_AuthenticatedId, user_Id)), operations = dcount(operation_Id),
                    firstSeen = min(timestamp), lastSeen = max(timestamp),
                    versions = make_set_if(application_Version, isnotempty(application_Version), 10), services = make_set(cloud_RoleName, 5),
                    type = take_any(type), method = take_any(outerMethod), message = take_any(outerMessage),
                    sampleOp = take_anyif(operation_Id, timestamp > ago(1d)), anyOp = take_any(operation_Id)
                    by problemId
        | join kind=leftouter series on problemId
        | order by last24h desc, total desc
        | take 500
        """;

    public static readonly TimeSpan IssuesRange = TimeSpan.FromDays(15);

    public static IssueSummary ToIssue(LogRow row, string? sourceId = null)
    {
        var sample = row.Str("sampleOp");
        return new IssueSummary
        {
            ProblemId = row.Str("problemId"),
            Type = row.Str("type"),
            Method = row.Str("method"),
            Message = row.Str("message"),
            Services = row.Strings("services"),
            Versions = row.Strings("versions"),
            Total = row.Long("total"),
            Last24h = row.Long("last24h"),
            Previous24h = row.Long("prev24h"),
            Users = row.Long("users"),
            Operations = row.Long("operations"),
            FirstSeen = row.Time("firstSeen"),
            LastSeen = row.Time("lastSeen"),
            SampleOperationId = sample.Length > 0 ? sample : row.Str("anyOp") is { Length: > 0 } any ? any : null,
            Trend = row.Array("trend").Select(e => e.TryGetInt64(out var n) ? n : 0).ToList(),
            SourceId = sourceId,
        };
    }

    // ---- Operations ----

    public static string FindOperationsQuery(OperationSearch search)
    {
        var v = Quote(search.Text.Trim());
        return $"""
            let windowStart = {Time(search.From)};
            let windowEnd = {Time(search.To)};
            let ops = union requests, dependencies, exceptions, traces, customEvents, pageViews
                | where timestamp between (windowStart .. windowEnd)
                | where operation_Id == {v} or user_Id == {v} or user_AuthenticatedId == {v} or session_Id == {v}
                    or url contains {v} or outerMessage contains {v} or innermostMessage contains {v} or message contains {v}
                    or tostring(customDimensions) contains {v}
                | where isnotempty(operation_Id)
                | distinct operation_Id
                | take 200;
            union requests, dependencies, exceptions, traces
            | where timestamp between ((windowStart - 1h) .. (windowEnd + 1h)) and operation_Id in (ops)
            | summarize start = min(timestamp),
                        name = take_anyif(name, itemType == "request" and isempty(operation_ParentId)),
                        anyRequest = take_anyif(name, itemType == "request"),
                        user = take_anyif(coalesce(user_AuthenticatedId, user_Id), isnotempty(coalesce(user_AuthenticatedId, user_Id))),
                        role = take_anyif(cloud_RoleName, itemType == "request"),
                        items = count(),
                        failures = countif(success == false or itemType == "exception"),
                        exceptions = countif(itemType == "exception")
                        by operation_Id
            | extend name = coalesce(name, anyRequest)
            | order by failures desc, start desc
            | take 100
            """;
    }

    public static OperationMatch ToOperation(LogRow row) => new(
        row.Str("operation_Id"), row.Time("start"), row.Str("name"), row.Str("user"), row.Str("role"),
        (int)row.Long("items"), (int)row.Long("failures"), (int)row.Long("exceptions"));

    public static string CallsQuery(string operationId, DateTimeOffset? around)
    {
        var timeFilter = around is { } t ? $"| where timestamp between ({Time(t.AddDays(-1))} .. {Time(t.AddDays(1))})\n" : "";
        return $"""
            union requests, dependencies, exceptions, traces, customEvents
            {timeFilter}| where operation_Id == {Quote(operationId)}
            | project timestamp, itemType, id, operation_ParentId, name = coalesce(name, type, message), duration, success, resultCode,
                      target, cloud_RoleName, cloud_RoleInstance, problemId, severityLevel,
                      detail = coalesce(innermostMessage, outerMessage, message, data, url, ''),
                      type, outerMessage, innermostType, innermostMessage, outerMethod
            | order by timestamp asc
            | take 2000
            """;
    }

    public static CallRecord ToCall(LogRow row)
    {
        var itemType = row.Str("itemType");
        var level = row["severityLevel"] is null ? (int?)null : (int)row.Long("severityLevel");
        return new CallRecord
        {
            Timestamp = row.Time("timestamp"),
            ItemType = itemType,
            Name = row.Str("name"),
            Duration = row["duration"] switch { TimeSpan t => t, null => TimeSpan.Zero, _ => TimeSpan.FromMilliseconds(row.Double("duration")) },
            Failed = itemType == "exception" || row.Bool("success") == false,
            ResultCode = row.Str("resultCode"),
            Target = row.Str("target"),
            Role = row.Str("cloud_RoleName"),
            Instance = row.Str("cloud_RoleInstance"),
            Id = row.Str("id"),
            ParentId = row.Str("operation_ParentId"),
            ProblemId = row.Str("problemId"),
            Detail = row.Str("detail"),
            DependencyType = itemType == "dependency" ? row.Str("type") : "",
            OuterMessage = row.Str("outerMessage"),
            InnermostType = row.Str("innermostType"),
            InnermostMessage = row.Str("innermostMessage"),
            Method = row.Str("outerMethod"),
            SeverityLevel = level,
        };
    }

    /// <summary>Null when there are no requests or dependencies to compare.</summary>
    public static string? BaselinesQuery(IReadOnlyList<CallRecord> calls)
    {
        var names = calls.Where(c => c.ItemType is "request" or "dependency").Select(c => c.Name).Distinct().Take(60).ToList();
        if (names.Count == 0)
            return null;
        var end = calls[0].Timestamp;
        return $"""
            union requests, dependencies
            | where timestamp between ({Time(end.AddDays(-7))} .. {Time(end)})
            | where name in ({string.Join(", ", names.Select(Quote))})
            | summarize count = count(), p50 = percentile(duration, 50), p95 = percentile(duration, 95),
                        failurePct = round(100.0 * countif(success == false) / count(), 2)
                        by itemType, cloud_RoleName, name, target = iff(itemType == "dependency", target, "")
            """;
    }

    public static CallBaseline ToBaseline(LogRow row) => new(
        row.Str("itemType"), row.Str("cloud_RoleName"), row.Str("name"), row.Str("target"),
        row.Long("count"), row.Double("p50"), row.Double("p95"), row.Double("failurePct"));

    /// <summary>The table and filter that find other occurrences of the same failure.</summary>
    public static FailureSignature? SignatureOf(CallRecord root) => root.ItemType switch
    {
        "exception" when root.ProblemId.Length > 0 =>
            new FailureSignature("exceptions", $"problemId == {Quote(root.ProblemId)}", root.ProblemId),
        "dependency" =>
            new FailureSignature("dependencies", $"success == false and target == {Quote(root.Target)} and name == {Quote(root.Name)}", $"failed {CallAnalyzer.Describe(root)}"),
        "request" =>
            new FailureSignature("requests", $"success == false and name == {Quote(root.Name)} and resultCode == {Quote(root.ResultCode)}", $"{root.Name} returning {root.ResultCode}"),
        _ => null,
    };

    public static string BlastRadiusQuery(FailureSignature signature, DateTimeOffset t) => $"""
        {signature.Table}
        | where timestamp between ({Time(t.AddDays(-7))} .. {Time(t.AddHours(12))})
        | where {signature.Filter}
        | extend around = timestamp between ({Time(t.AddHours(-12))} .. {Time(t.AddHours(12))})
        | summarize aroundCount = countif(around), aroundOperations = dcountif(operation_Id, around),
                    aroundUsers = dcountif(coalesce(user_AuthenticatedId, user_Id), around and isnotempty(coalesce(user_AuthenticatedId, user_Id))),
                    total = count(), firstSeen = min(timestamp)
        """;

    /// <summary>Null when the failure didn't happen at all in the window (a resource that never saw it).</summary>
    public static BlastRadius? ToBlastRadius(FailureSignature signature, LogRow row) =>
        row.Long("total") == 0
            ? null
            : new BlastRadius(signature.Description, row.Long("aroundCount"), row.Long("aroundOperations"), row.Long("aroundUsers"), row.Long("total"),
                row.Time("firstSeen") is var first && first != default ? first : null);

    // ---- Performance ----

    /// <summary>The API time range: the queries go back 8 days themselves.</summary>
    public static readonly TimeSpan PerformanceRange = TimeSpan.FromDays(9);

    // "period", not "window": avoid anything that might be a KQL keyword as a column name.
    public static string DependencyQuery(long minimumCalls = 50) => $"""
        dependencies
        | where timestamp > ago(8d)
        | extend period = iff(timestamp > ago(24h), 'recent', 'base')
        | summarize n = count(), p50 = percentile(duration, 50), p95 = percentile(duration, 95), failed = countif(success == false) by period, role = cloud_RoleName, type, target
        | where n >= {minimumCalls}
        | take 5000
        """;

    public static string RequestQuery(long minimumCalls = 50) => $"""
        requests
        | where timestamp > ago(8d)
        | extend period = iff(timestamp > ago(24h), 'recent', 'base')
        | summarize n = count(), p50 = percentile(duration, 50), p95 = percentile(duration, 95), failed = countif(success == false) by period, role = cloud_RoleName, name
        | where n >= {minimumCalls}
        | take 5000
        """;

    public static PerfRow ToPerfRow(LogRow row, PerfKind kind, string? resourceId = null) => new(
        row.Str("period"), kind, row.Str("role"), kind == PerfKind.Dependency ? row.Str("type") : "",
        row.Str(kind == PerfKind.Dependency ? "target" : "name"), row.Long("n"), row.Double("p50"), row.Double("p95"), row.Long("failed"), resourceId);

    /// <summary>The 5 slowest calls in a group in the last 24 hours.</summary>
    public static string SlowestQuery(PerfGroup g) => g.Kind == PerfKind.Dependency
        ? $"""
          dependencies
          | where timestamp > ago(24h) and cloud_RoleName == {Quote(g.Role)} and type == {Quote(g.Type)} and target == {Quote(g.Target)}
          | top 5 by duration desc
          | project timestamp, name, duration, success, resultCode, operation_Id, detail = substring(data, 0, 300)
          """
        : $"""
          requests
          | where timestamp > ago(24h) and cloud_RoleName == {Quote(g.Role)} and name == {Quote(g.Target)}
          | top 5 by duration desc
          | project timestamp, name, duration, success, resultCode, operation_Id, detail = url
          """;

    public static SlowCall ToSlowCall(LogRow row) => new(
        row.Time("timestamp"), row.Str("name"), row.Double("duration"), row.Bool("success") ?? false, row.Str("resultCode"), row.Str("operation_Id"), row.Str("detail"));

    /// <summary>The group's P50 and P95 per 6 hours over the 8 days.</summary>
    public static string TrendQuery(PerfGroup g) => g.Kind == PerfKind.Dependency
        ? $"dependencies\n| where timestamp > ago(8d) and cloud_RoleName == {Quote(g.Role)} and type == {Quote(g.Type)} and target == {Quote(g.Target)}\n| summarize p50 = percentile(duration, 50), p95 = percentile(duration, 95), calls = count() by bin(timestamp, 6h)\n| render timechart"
        : $"requests\n| where timestamp > ago(8d) and cloud_RoleName == {Quote(g.Role)} and name == {Quote(g.Target)}\n| summarize p50 = percentile(duration, 50), p95 = percentile(duration, 95), calls = count() by bin(timestamp, 6h)\n| render timechart";

    // ---- Service targets ----

    /// <summary>
    /// Counts per service and window in one pass. Each service brings its names (it may report under an alias), its
    /// latency threshold and window; itemCount keeps the counts right when telemetry is sampled.
    /// </summary>
    public static string SloQuery(IReadOnlyList<SloRequest> services)
    {
        var rows = services.SelectMany(s => s.Names.Prepend(s.Service).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Select(name =>
            $"{Quote(name)}, {Quote(s.Service)}, {(s.LatencyMs ?? 1e12).ToString(CultureInfo.InvariantCulture)}, {s.WindowDays}"));
        var days = services.Max(s => s.WindowDays);
        static string Window(string name, string since) =>
            $"t{name} = sumif(itemCount, {since}), f{name} = sumif(itemCount, {since} and success == false), s{name} = sumif(itemCount, {since} and duration > slowMs)";
        return $"""
            let targets = datatable(roleName: string, service: string, slowMs: real, windowDays: int) [
                {string.Join(",\n    ", rows)}
            ];
            requests
            | where timestamp > ago({days}d)
            | lookup kind=inner targets on $left.cloud_RoleName == $right.roleName
            | summarize {Window("5m", "timestamp > ago(5m)")},
                        {Window("30m", "timestamp > ago(30m)")},
                        {Window("1h", "timestamp > ago(1h)")},
                        {Window("6h", "timestamp > ago(6h)")},
                        {Window("win", "timestamp > ago(1d * windowDays)")}
                        by service
            """;
    }

    public static TimeSpan SloRange(IReadOnlyList<SloRequest> services) => TimeSpan.FromDays(services.Max(s => s.WindowDays)) + TimeSpan.FromHours(1);

    public static (string Service, SloWindows Windows) ToSloWindows(LogRow row)
    {
        SloCounts C(string w) => new(row.Double($"t{w}"), row.Double($"f{w}"), row.Double($"s{w}"));
        return (row.Str("service"), new SloWindows(C("5m"), C("30m"), C("1h"), C("6h"), C("win")));
    }

    // ---- Stray telemetry ----

    public static string RolesQuery(TimeSpan window) => $"""
        union isfuzzy=true requests, dependencies, traces, exceptions
        | where timestamp > ago({Minutes(window)}) and isnotempty(cloud_RoleName)
        | summarize items = count(), instances = strcat_array(make_set(cloud_RoleInstance, 5), ", ") by cloud_RoleName
        """;

    /// <summary>
    /// Containers are left out here rather than afterwards: only a few instance names come back, so a laptop could be
    /// lost among a service's replicas.
    /// </summary>
    public static string LocalTrafficQuery(TimeSpan window) => $"""
        requests
        | where timestamp > ago({Minutes(window)})
        | extend host = tostring(parse_url(url).Host), port = tostring(parse_url(url).Port)
        | where {AppInsightsMap.IsLocalHost} and not({AppInsightsMap.IsContainer})
        | summarize requests = count(), instances = strcat_array(make_set(cloud_RoleInstance, 5), ", "),
                    hosts = strcat_array(make_set(iff(isempty(port), host, strcat(host, ':', port)), 5), ", ") by cloud_RoleName
        """;

    public static TelemetryRole ToRole(LogRow row) => new(row.Str("cloud_RoleName"), row.Long("items"), row.Str("instances"));

    public static LocalTraffic ToLocal(LogRow row) => new(row.Str("cloud_RoleName"), row.Long("requests"), row.Str("instances"), row.Str("hosts"));

    // ---- Releases ----

    /// <summary>itemCount keeps the counts right when telemetry is sampled.</summary>
    public static string VersionsQuery(TimeSpan lookback) => $"""
        requests
        | where timestamp > ago({Minutes(lookback)}) and isnotempty(cloud_RoleName)
        | summarize firstSeen = min(timestamp), lastSeen = max(timestamp), requests = sum(itemCount), recent = sumif(itemCount, timestamp > ago(30m))
                    by cloud_RoleName, application_Version
        """;

    public static VersionObservation ToVersion(LogRow row) => new(row.Str("cloud_RoleName"), row.Str("application_Version"),
        row.Time("firstSeen"), row.Time("lastSeen"), row.Long("requests"), row.Long("recent"));

    /// <summary>Keeps the old version's rows in the hour before the release and the new version's after it.</summary>
    private static string PhaseFilter(ReleaseWindow w) => $"""
        | where cloud_RoleName =~ {Quote(w.Service)} and timestamp between ({Time(w.Start)} .. {Time(w.End)})
        | extend phase = case(timestamp < {Time(w.At)} and application_Version == {Quote(w.PreviousVersion ?? "")}, "before",
                              timestamp >= {Time(w.At)} and application_Version == {Quote(w.Version)}, "after", "")
        | where isnotempty(phase)
        """;

    public static string ReleaseHealthQuery(ReleaseWindow w) => $"""
        requests
        {PhaseFilter(w)}
        | summarize requests = sum(itemCount), failures = sumif(itemCount, success == false), p95 = percentile(duration, 95) by phase
        """;

    public static string ReleaseExceptionsQuery(ReleaseWindow w) => $"""
        exceptions
        | where cloud_RoleName =~ {Quote(w.Service)} and timestamp between ({Time(w.At - ReleaseWindow.ExceptionHistory)} .. {Time(w.End)})
        | summarize before7d = sumif(itemCount, timestamp < {Time(w.At)}),
                    beforeWindow = sumif(itemCount, timestamp >= {Time(w.Start)} and timestamp < {Time(w.At)} and application_Version == {Quote(w.PreviousVersion ?? "")}),
                    after = sumif(itemCount, timestamp >= {Time(w.At)} and application_Version == {Quote(w.Version)}),
                    message = take_any(outerMessage), operationId = take_anyif(operation_Id, timestamp >= {Time(w.At)}),
                    exType = take_any(type), innerType = take_any(innermostType), innerMessage = take_any(innermostMessage)
                    by problemId
        | where after > 0 or beforeWindow > 0
        """;

    /// <summary>The failed calls' result codes say why they failed: HTTP status, SQL error number, "Canceled"...</summary>
    public static string ReleaseDependenciesQuery(ReleaseWindow w) => $"""
        dependencies
        {PhaseFilter(w)}
        | summarize total = sum(itemCount), failed = sumif(itemCount, success == false), depType = take_any(type),
                    codes = strcat_array(make_set_if(resultCode, success == false and isnotempty(resultCode), 5), ',') by target, phase
        """;

    public static PhaseRow ToPhase(LogRow row) => new(row.Str("phase") == "after", row.Long("requests"), row.Long("failures"), row.Double("p95"));

    public static ExceptionRow ToExceptionRow(LogRow row) => new(row.Str("problemId"), row.Long("before7d"), row.Long("beforeWindow"), row.Long("after"),
        row.Str("message"), row.Str("operationId"), row.Str("exType"), row.Str("innerType"), row.Str("innerMessage"));

    public static DependencyRow ToDependencyRow(LogRow row) => new(row.Str("target"), row.Str("phase") == "after", row.Long("total"), row.Long("failed"), row.Str("depType"),
        row.Str("codes").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    // ---- Helpers ----


    /// <summary>A single-quoted KQL string.</summary>
    public static string Quote(string s) => ResourceGraph.Literal(s);

    public static string Time(DateTimeOffset t) => $"datetime({t.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ})";

    private static string Minutes(TimeSpan window) => $"{Math.Max(window.TotalMinutes, 15):0}m";

    /// <summary>
    /// The API time range is counted back from now, so a query about the past must reach back far enough to cover it.
    /// </summary>
    public static TimeSpan RangeEndingAt(TimeSpan range, DateTimeOffset? end, DateTimeOffset now) =>
        end is { } e && e < now ? range + (now - e) : range;
}
