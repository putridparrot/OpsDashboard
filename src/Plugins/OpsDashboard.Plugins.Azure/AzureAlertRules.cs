using System.Globalization;
using System.Text.Json;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>One metric criterion of a metric alert (or the measured value of a log alert).</summary>
public sealed record AlertCriterion(string Metric, double? Value, string Operator, string Threshold, string Aggregation);

/// <summary>What could be read cheaply from an Azure Monitor alert's context.</summary>
public sealed record AlertContext
{
    public IReadOnlyList<AlertCriterion> Metrics { get; init; } = [];

    /// <summary>Log alerts: the KQL the rule runs, its result (count or measured value) and threshold.</summary>
    public string? Query { get; init; }
    public double? Result { get; init; }
    public string? Operator { get; init; }
    public string? Threshold { get; init; }
    public string? WindowSize { get; init; }

    /// <summary>Log alerts: a link to the search results in the portal.</summary>
    public string? ResultsLink { get; init; }

    /// <summary>Activity log alerts: the operation, its status and who made it.</summary>
    public string? OperationName { get; init; }
    public string? Status { get; init; }
    public string? Caller { get; init; }

    /// <summary>Smart detector alerts: what it detected.</summary>
    public string? Detection { get; init; }

    public bool IsEmpty => Metrics.Count == 0 && Query is null && Result is null && OperationName is null && Detection is null && Status is null;
}

/// <summary>
/// Azure Monitor alerts from Resource Graph's <c>alertsmanagementresources</c> table: the query, reading rows, severity,
/// what kind of alert it is and what its context says. Pure, so unit tested.
/// </summary>
public static class AzureAlertRules
{
    public const string SourceName = "Azure Monitor alerts";

    /// <summary>
    /// Alerts that started in the last <paramref name="history"/>, plus any still firing (stateless alerts stay
    /// "Fired" until someone closes them). Resource group scopes keep alerts on resources in those groups, and alerts
    /// on whole subscriptions (no group).
    /// </summary>
    public static string Query(IReadOnlyList<CloudScope> scopes, TimeSpan history) =>
        $"""
        alertsmanagementresources
        | where type =~ 'microsoft.alertsmanagement/alerts'
        | extend e = properties.essentials
        | extend startDateTime = todatetime(e.startDateTime), monitorCondition = tostring(e.monitorCondition), alertState = tostring(e.alertState), targetResourceGroup = tostring(e.targetResourceGroup)
        | where {ScopeFilter(scopes)}
        | where startDateTime >= ago({(int)Math.Ceiling(history.TotalHours)}h) or (monitorCondition =~ 'Fired' and alertState !~ 'Closed')
        | project id, name, severity = tostring(e.severity), signalType = tostring(e.signalType), monitorService = tostring(e.monitorService),
            monitorCondition, alertState, targetResource = tostring(e.targetResource), targetResourceName = tostring(e.targetResourceName),
            targetResourceType = tostring(e.targetResourceType), alertRule = tostring(e.alertRule), startDateTime,
            resolvedDateTime = tostring(e.monitorConditionResolvedDateTime), description = tostring(e.description), context = properties.context
        | order by startDateTime desc
        """.Replace("\r", "");

    /// <summary>Whole subscriptions, or a resource group's alerts plus subscription-wide ones.</summary>
    internal static string ScopeFilter(IReadOnlyList<CloudScope> scopes)
    {
        var filters = scopes
            .Select(s => s.Kind switch
            {
                ScopeKinds.Subscription => $"subscriptionId =~ {ResourceGraph.Literal(s.Id)}",
                ScopeKinds.ResourceGroup when AzureScopes.SubscriptionIdOf(s) is { } sub && AzureScopes.ResourceGroupNameOf(s) is { } rg =>
                    $"(subscriptionId =~ {ResourceGraph.Literal(sub)} and (isempty(targetResourceGroup) or targetResourceGroup =~ {ResourceGraph.Literal(rg)}))",
                _ => null,
            })
            .OfType<string>()
            .Distinct()
            .ToList();
        return filters.Count == 0 ? "false" : string.Join(" or ", filters);
    }

    public static IReadOnlyList<CloudAlert> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var alerts = new List<CloudAlert>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var id = Str(row, "id");
            if (id.Length == 0 || Time(row, "startDateTime") is not { } start)
                continue;

            var context = row.TryGetProperty("context", out var c) ? c.ValueKind switch
            {
                JsonValueKind.String => c.GetString() ?? "",
                JsonValueKind.Object or JsonValueKind.Array => c.GetRawText(),
                _ => "",
            } : "";
            var parsed = ParseContext(context);
            var severity = Str(row, "severity");
            var service = Str(row, "monitorService");
            alerts.Add(new CloudAlert(ProviderNames.Azure, id, Str(row, "name"), SeverityOf(severity), start, SourceName)
            {
                SeverityLabel = severity,
                MonitorService = service,
                Fired = Str(row, "monitorCondition").Equals("Fired", StringComparison.OrdinalIgnoreCase),
                State = Str(row, "alertState"),
                TargetId = Str(row, "targetResource"),
                TargetName = Str(row, "targetResourceName"),
                TargetType = Str(row, "targetResourceType"),
                RuleId = Str(row, "alertRule"),
                Resolved = Time(row, "resolvedDateTime"),
                Description = Str(row, "description"),
                ConditionSummary = Summary(parsed),
                KindExplanation = Explain(service, Str(row, "signalType")),
                Query = parsed.Query,
                ResultsLink = parsed.ResultsLink,
                ContextText = ContextText(context),
                Link = $"https://portal.azure.com/#view/Microsoft_Azure_Monitoring_Alerts/AlertDetails.ReactView/alertId~/{Uri.EscapeDataString(id)}",
            });
        }
        return alerts;
    }

    /// <summary>Sev0 critical, Sev1 error, Sev2 and Sev3 warning, Sev4 info.</summary>
    public static Severity SeverityOf(string? azureSeverity) => (azureSeverity ?? "").Trim().ToLowerInvariant() switch
    {
        "sev0" or "0" => Severity.Critical,
        "sev1" or "1" => Severity.Error,
        "sev2" or "2" or "sev3" or "3" => Severity.Warning,
        "sev4" or "4" => Severity.Info,
        _ => Severity.Warning,
    };

    /// <summary>A plain-English line on what kind of alert it is and where to look.</summary>
    public static string Explain(string? monitorService, string? signalType)
    {
        var service = (monitorService ?? "").Trim();
        var signal = (signalType ?? "").Trim();
        bool Is(string text) => service.Contains(text, StringComparison.OrdinalIgnoreCase);

        if (Is("Site Recovery"))
            return "Azure Site Recovery: a replication or agent problem. Replication health turned critical, the recovery point objective was missed, or the Mobility agent or process server stopped reporting. Look at the replicated item's health and errors in its Recovery Services vault.";
        if (Is("SmartDetector") || Is("Smart Detector"))
            return "App Insights smart detection, such as Failure Anomalies: Azure spotted an unusual rise in failed requests or dependency calls (or a slowdown) against the app's own normal pattern. The alert in the portal lists the failing operations, exceptions and dependencies it found.";
        if (Is("Prometheus"))
            return "A Prometheus rule (Azure Monitor managed Prometheus): a PromQL expression stayed true for its 'for' period. Run the rule's expression in the workspace's Prometheus explorer around the start time.";
        if (Is("ServiceHealth") || Is("Service Health"))
            return "A Service Health alert: Azure posted an outage, planned maintenance or advisory for your subscription. Azure status in this app, or Service Health in the portal, has the details.";
        if (Is("Resource Health"))
            return "A Resource Health alert: Azure reported the target as unavailable or degraded. Its Resource Health blade says whether Azure or something you did caused it.";
        if (Is("ActivityLog") || Is("Activity Log") || signal.Equals("Activity Log", StringComparison.OrdinalIgnoreCase))
        {
            var category = service.Replace("ActivityLog", "", StringComparison.OrdinalIgnoreCase).Trim();
            return category.ToLowerInvariant() switch
            {
                "autoscale" => "An activity log alert on autoscale: the target scaled out or in, or an autoscale action failed. The context says which.",
                "policy" => "An activity log alert on Azure Policy: a policy denied or audited an operation on the target. The context names the operation and the policy.",
                "security" => "An activity log alert from Defender for Cloud: a security event on the target. Look at it in Defender for Cloud.",
                "recommendation" => "An activity log alert on an Azure Advisor recommendation for the target.",
                _ => "An activity log alert: an Azure operation on a resource (create, update, delete, a restart, a role change) matched the rule. The context says which operation, who made it and whether it succeeded.",
            };
        }
        if (signal.Equals("Log", StringComparison.OrdinalIgnoreCase) || Is("Log Alerts") || Is("Log Analytics") || Is("Application Insights"))
            return "A log search alert: a KQL query rule on a Log Analytics workspace or App Insights found rows (or a value) past its threshold. Open the rule's query and run it over the alert's time window to see the rows behind it.";
        if (signal.Equals("Metric", StringComparison.OrdinalIgnoreCase) || Is("Platform"))
            return "A metric alert: a platform metric crossed the rule's threshold (static or dynamic) over its window. Compare the metric's value with the threshold, then look at the metric's chart for the target around the start time.";
        return $"An Azure Monitor alert{(service.Length > 0 ? $" from {service}" : "")}. Open it in the portal for its condition and context.";
    }

    // ---------- Context ----------

    private const int MaxDepth = 8;

    /// <summary>
    /// The cheap, useful bits of an alert's context: metric criteria (name, value, operator, threshold), a log alert's
    /// query, result and results link, an activity log alert's operation, status and caller, a smart detector's
    /// summary. Shapes vary by alert type and schema version, so known field names are looked for at any depth.
    /// </summary>
    public static AlertContext ParseContext(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith('{') && !json.TrimStart().StartsWith('"'))
            return new AlertContext();

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
            // Some alert types keep their context as a JSON string inside the JSON.
            if (root.ValueKind == JsonValueKind.String && root.GetString() is { } inner && inner.TrimStart().StartsWith('{'))
            {
                using var innerDoc = JsonDocument.Parse(inner);
                root = innerDoc.RootElement.Clone();
            }
        }
        catch (JsonException)
        {
            return new AlertContext();
        }

        var metrics = new List<AlertCriterion>();
        var found = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        Walk(root, 0, metrics, found);

        string? Text(params string[] names)
        {
            foreach (var name in names)
            {
                if (found.TryGetValue(name, out var v) && Scalar(v) is { Length: > 0 } s)
                    return s;
            }
            return null;
        }

        var query = Text("searchQuery");
        var result = Number(Text("ResultCount", "metricValue"));
        // A log alert's allOf item also carries metricValue/operator/threshold; report it once, as the log result.
        var logCriterion = query is not null ? metrics.FirstOrDefault(m => m.Metric.Length == 0) : null;
        return new AlertContext
        {
            Metrics = metrics.Where(m => m.Metric.Length > 0).ToList(),
            Query = query,
            Result = logCriterion?.Value ?? (query is not null ? result : null),
            Operator = NullIfEmpty(logCriterion?.Operator) ?? (query is not null ? Text("operator") : null),
            Threshold = NullIfEmpty(logCriterion?.Threshold) ?? (query is not null ? Text("threshold") : null),
            WindowSize = Text("windowSize", "SearchIntervalInMinutes"),
            ResultsLink = Text("linkToFilteredSearchResultsUI", "linkToSearchResultsUI", "LinkToSearchResults"),
            OperationName = Text("operationName"),
            Status = Text("status"),
            Caller = Text("caller"),
            Detection = Text("DetectionSummary"),
        };
    }

    private static void Walk(JsonElement e, int depth, List<AlertCriterion> metrics, Dictionary<string, JsonElement> found)
    {
        if (depth > MaxDepth)
            return;
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
                Walk(item, depth + 1, metrics, found);
            return;
        }
        if (e.ValueKind != JsonValueKind.Object)
            return;

        // A criterion: has a metric name, or (log alerts V2) a measured value against a threshold.
        var hasMetric = e.TryGetProperty("metricName", out var metricName);
        if (hasMetric || e.TryGetProperty("metricValue", out _) && e.TryGetProperty("threshold", out _))
        {
            metrics.Add(new AlertCriterion(
                hasMetric ? Scalar(metricName) : "",
                Number(Scalar(Prop(e, "metricValue"))),
                Scalar(Prop(e, "operator")),
                Scalar(Prop(e, "threshold")),
                Scalar(Prop(e, "timeAggregation"))));
        }
        foreach (var p in e.EnumerateObject())
        {
            if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                Walk(p.Value, depth + 1, metrics, found);
            else
                found.TryAdd(p.Name, p.Value); // shallowest first wins (parents are visited before children)
        }
    }

    private static JsonElement Prop(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v : default;

    private static string Scalar(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Number => v.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => "",
    };

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>"GreaterThan" as "&gt;", and so on.</summary>
    public static string OperatorSymbol(string? op) => (op ?? "").Trim().ToLowerInvariant() switch
    {
        "greaterthan" or "gt" or ">" => ">",
        "greaterthanorequal" or "ge" or ">=" => "≥",
        "lessthan" or "lt" or "<" => "<",
        "lessthanorequal" or "le" or "<=" => "≤",
        "equals" or "equal" or "eq" or "=" => "=",
        "greaterorlessthan" => "outside the bounds",
        "" => "",
        var other => other,
    };

    private static string Num(double value) =>
        value.ToString(Math.Abs(value) >= 100 || value == Math.Floor(value) ? "#,##0.##" : "0.###", CultureInfo.InvariantCulture);

    /// <summary>One line on what the context says, e.g. "Percentage CPU (Average) was 92.5, threshold &gt; 80". Empty when nothing was read.</summary>
    public static string Summary(AlertContext c)
    {
        var parts = new List<string>();
        foreach (var m in c.Metrics.Take(3))
        {
            var name = m.Aggregation.Length > 0 ? $"{m.Metric} ({m.Aggregation})" : m.Metric;
            var value = m.Value is { } v ? $" was {Num(v)}" : "";
            var threshold = m.Threshold.Length > 0 ? $", threshold {OperatorSymbol(m.Operator)} {m.Threshold}".Replace("  ", " ") : "";
            parts.Add($"{name}{value}{threshold}");
        }
        if (c.Query is not null)
        {
            var result = c.Result is { } r ? $"Query result {Num(r)}" : "Query matched";
            var threshold = c.Threshold is { Length: > 0 } t ? $", threshold {OperatorSymbol(c.Operator)} {t}".Replace("  ", " ") : "";
            parts.Add(result + threshold);
        }
        if (c.OperationName is not null)
            parts.Add($"Operation {c.OperationName}{(c.Status is { } s ? $" ({s})" : "")}{(c.Caller is { } who ? $" by {who}" : "")}");
        if (c.Detection is not null)
            parts.Add(c.Detection);
        return string.Join("; ", parts);
    }

    /// <summary>The context as indented JSON, cut to <paramref name="max"/> characters.</summary>
    public static string ContextText(string? json, int max = 4000)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "";
        string text;
        try
        {
            using var doc = JsonDocument.Parse(json);
            text = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (JsonException)
        {
            text = json;
        }
        return text.Length <= max ? text : text[..max].TrimEnd() + "…";
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        Str(e, name) is { Length: > 0 } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}
