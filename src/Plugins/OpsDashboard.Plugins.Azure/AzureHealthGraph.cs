using System.Globalization;
using System.Text.Json;
using System.Xml;
using OpsDashboard.Core.Alerts;
using OpsDashboard.Core.Expiry;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Messaging;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Pipelines;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Pure parts of reading Azure for expiry, Service Bus, background jobs and alerts: queries, URLs and turning Azure's JSON
/// into the core records. Only metadata is read: never secret values, message bodies or run inputs and outputs.
/// </summary>
public static class AzureHealthGraph
{
    public const string KeyVaultSecret = "Key Vault secret";
    public const string KeyVaultCertificate = "Key Vault certificate";
    public const string AppSecret = "App registration secret";
    public const string AppCertificate = "App registration certificate";
    public const string DataFactory = "Data Factory";
    public const string LogicApp = "Logic App";

    public const string ServiceBusApi = "2021-11-01";
    public const string VaultScope = "https://vault.azure.net/.default";
    public const string GraphScope = "https://graph.microsoft.com/.default";
    public const string OwnedAppsUrl =
        "https://graph.microsoft.com/v1.0/me/ownedObjects/microsoft.graph.application?$select=appId,displayName,passwordCredentials,keyCredentials&$top=100";

    /// <summary>Resources of one type in the scopes, with a few extra columns.</summary>
    public static string ResourcesQuery(IReadOnlyList<Core.Model.CloudScope> scopes, string type, string extend) =>
        $"""
        resources
        | where type =~ '{type}'
        | where {ResourceGraph.ScopeFilter(scopes)}
        | extend {extend}
        | project-away properties
        | order by name asc
        """.Replace("\r", "");

    public static string Portal(string resourceId, string? blade = null) =>
        $"https://portal.azure.com/#@/resource{resourceId}{(blade is null ? "" : "/" + blade)}";

    // ---------- Expiry ----------

    /// <summary>A Key Vault list item (secret or certificate) as an expiring item; null when disabled or a certificate's managed secret.</summary>
    public static ExpiringItem? VaultItem(JsonElement e, string kind, string vault, string vaultId, string environment)
    {
        if (e.TryGetProperty("managed", out var managed) && managed.ValueKind == JsonValueKind.True)
            return null; // certificates also appear as managed secrets: list them once, as certificates
        var attributes = e.TryGetProperty("attributes", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
        if (attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
            return null; // disabled: nothing depends on it working
        DateTimeOffset? expires = attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
        var name = Str(e, "id").TrimEnd('/').Split('/')[^1];
        return new ExpiringItem(kind, name, vault, expires)
        {
            Provider = ProviderNames.Azure,
            EnvironmentName = environment,
            ResourceId = vaultId,
            Url = Portal(vaultId, kind == KeyVaultCertificate ? "certificates" : "secrets"),
        };
    }

    /// <summary>The client secrets and certificates of one app registration (Microsoft Graph <c>application</c>).</summary>
    public static IEnumerable<ExpiringItem> AppCredentials(JsonElement app)
    {
        var name = Str(app, "displayName");
        var link = $"https://portal.azure.com/#view/Microsoft_AAD_RegisteredApps/ApplicationMenuBlade/~/Credentials/appId/{Str(app, "appId")}";
        foreach (var (property, kind) in new[] { ("passwordCredentials", AppSecret), ("keyCredentials", AppCertificate) })
        {
            if (!app.TryGetProperty(property, out var credentials) || credentials.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var credential in credentials.EnumerateArray())
            {
                var keyId = Str(credential, "keyId");
                var label = Str(credential, "displayName") is { Length: > 0 } d ? d : keyId[..Math.Min(8, keyId.Length)];
                yield return new ExpiringItem(kind, label, name, Time(Str(credential, "endDateTime"))) { Provider = ProviderNames.Azure, Url = link };
            }
        }
    }

    // ---------- Service Bus ----------

    public static string QueuesUrl(string namespaceId) => $"https://management.azure.com{namespaceId}/queues?api-version={ServiceBusApi}";

    public static string TopicsUrl(string namespaceId) => $"https://management.azure.com{namespaceId}/topics?api-version={ServiceBusApi}";

    public static string SubscriptionsUrl(string namespaceId, string topic) =>
        $"https://management.azure.com{namespaceId}/topics/{Uri.EscapeDataString(topic)}/subscriptions?api-version={ServiceBusApi}";

    /// <summary>A queue or subscription from ARM, with its counts and the settings that explain problems.</summary>
    public static MessageEntity Entity(JsonElement e, string ns, string nsId, string environment, string kind, string name)
    {
        var p = e.TryGetProperty("properties", out var props) ? props : default;
        var counts = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("countDetails", out var c) ? c : default;
        var (resourceGroup, nsName) = (nsId.Split('/') is { Length: > 4 } parts ? parts[4] : "", ns);
        var topic = kind == "Subscription" ? name.Split('/')[0] : null;
        var subscription = kind == "Subscription" ? name.Split('/')[^1] : null;
        return new MessageEntity
        {
            Provider = ProviderNames.Azure,
            Namespace = ns,
            NamespaceId = nsId,
            EnvironmentName = environment,
            Kind = kind,
            Name = name,
            Active = Count(counts, "activeMessageCount"),
            DeadLetter = Count(counts, "deadLetterMessageCount"),
            Scheduled = Count(counts, "scheduledMessageCount"),
            TransferDeadLetter = Count(counts, "transferDeadLetterMessageCount"),
            SizeBytes = Count(p, "sizeInBytes"),
            MaxSizeBytes = Count(p, "maxSizeInMegabytes") * 1024 * 1024,
            LastAccessed = Time(Str(p, "accessedAt")) is { Year: > 1 } accessed ? accessed : null,
            Status = Str(p, "status") is { Length: > 0 } s ? s : "Active",
            MaxDeliveryCount = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("maxDeliveryCount", out var mdc) && mdc.TryGetInt32(out var max) ? max : null,
            LockDuration = IsoDuration(Str(p, "lockDuration")),
            DefaultTimeToLive = IsoDuration(Str(p, "defaultMessageTimeToLive")),
            DeadLetterOnExpiration = Flag(p, "deadLetteringOnMessageExpiration"),
            DeadLetterOnFilterException = Flag(p, "deadLetteringOnFilterEvaluationExceptions"),
            RequiresSession = Flag(p, "requiresSession"),
            ForwardTo = Str(p, "forwardTo") is { Length: > 0 } f ? f : null,
            ForwardDeadLetteredTo = Str(p, "forwardDeadLetteredMessagesTo") is { Length: > 0 } fd ? fd : null,
            Url = Portal(kind == "Queue" ? $"{nsId}/queues/{name}" : $"{nsId}/topics/{topic}/subscriptions/{subscription}"),
            Command = kind == "Queue"
                ? $"az servicebus queue show -g {resourceGroup} --namespace-name {nsName} -n {name} --query countDetails"
                : $"az servicebus topic subscription show -g {resourceGroup} --namespace-name {nsName} --topic-name {topic} -n {subscription} --query countDetails",
        };
    }

    // ---------- Background jobs ----------

    public static string LogicAppRunsUrl(string workflowId, DateTimeOffset since) =>
        $"https://management.azure.com{workflowId}/runs?api-version=2016-06-01&$top=100&$filter={Uri.EscapeDataString($"startTime ge {since.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}")}";

    public static string LogicAppFailedActionsUrl(string workflowId, string runId) =>
        $"https://management.azure.com{workflowId}/runs/{Uri.EscapeDataString(runId)}/actions?api-version=2016-06-01&$filter={Uri.EscapeDataString("status eq 'Failed'")}";

    public static string PipelineRunsUrl(string factoryId) => $"https://management.azure.com{factoryId}/queryPipelineRuns?api-version=2018-06-01";

    public static string ActivityRunsUrl(string factoryId, string runId) =>
        $"https://management.azure.com{factoryId}/pipelineruns/{Uri.EscapeDataString(runId)}/queryActivityruns?api-version=2018-06-01";

    /// <summary>The body of Data Factory's run query: a read of run history, though it's a POST.</summary>
    public static string PipelineRunsBody(DateTimeOffset since, DateTimeOffset now, string? continuation) => JsonSerializer.Serialize(new
    {
        lastUpdatedAfter = since.UtcDateTime.ToString("O"),
        lastUpdatedBefore = now.UtcDateTime.AddMinutes(5).ToString("O"),
        continuationToken = continuation,
        orderBy = new[] { new { orderBy = "RunStart", order = "DESC" } },
    });

    public static string ActivityRunsBody(DateTimeOffset runStart, DateTimeOffset now) => JsonSerializer.Serialize(new
    {
        lastUpdatedAfter = runStart.UtcDateTime.AddHours(-1).ToString("O"),
        lastUpdatedBefore = now.UtcDateTime.AddMinutes(5).ToString("O"),
        filters = new[] { new { operand = "Status", @operator = "Equals", values = new[] { "Failed" } } },
    });

    public static JobRun? LogicAppRun(JsonElement r, string workflow, string workflowId, string environment)
    {
        var p = r.TryGetProperty("properties", out var props) ? props : default;
        if (Time(Str(p, "startTime")) is not { } start)
            return null;
        var e = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("error", out var err) ? err : default;
        var (error, code) = (Str(e, "message"), Str(e, "code"));
        return new JobRun(LogicApp, workflow, workflow, Str(p, "status"), start, environment)
        {
            Provider = ProviderNames.Azure,
            End = Time(Str(p, "endTime")),
            Message = error.Length > 0 ? error : code.Length > 0 ? code : null,
            ErrorCode = code.Length > 0 ? code : null,
            Url = Portal(workflowId, "logicApp"),
            RunId = Str(r, "name"),
            ResourceId = workflowId,
        };
    }

    public static JobRun? PipelineRun(JsonElement r, string factory, string factoryId, string environment)
    {
        if (Time(Str(r, "runStart")) is not { } start)
            return null;
        return new JobRun(DataFactory, factory, Str(r, "pipelineName"), Str(r, "status"), start, environment)
        {
            Provider = ProviderNames.Azure,
            End = Time(Str(r, "runEnd")),
            Message = Str(r, "message") is { Length: > 0 } m ? m : null,
            Url = $"https://adf.azure.com/en/monitoring/pipelineruns/{Str(r, "runId")}?factory={Uri.EscapeDataString(factoryId)}",
            RunId = Str(r, "runId"),
            ResourceId = factoryId,
        };
    }

    // Activity types that only wrap other activities: their error repeats the inner one, so they go last.
    private static readonly string[] ContainerActivities = ["ExecutePipeline", "ForEach", "IfCondition", "Until", "Switch"];

    /// <summary>The failed activities of a Data Factory run, innermost cause first.</summary>
    public static IReadOnlyList<JobFailureStep> ActivityFailures(IEnumerable<JsonElement> activities) =>
        activities
            .Where(a => Str(a, "status").Equals("Failed", StringComparison.OrdinalIgnoreCase))
            .Select(a =>
            {
                var error = a.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;
                return new JobFailureStep(Str(a, "activityName"), Str(a, "activityType"), NullIfEmpty(Str(error, "errorCode")), NullIfEmpty(Str(error, "message")), NullIfEmpty(Str(error, "failureType")))
                {
                    Start = Time(Str(a, "activityRunStart")),
                };
            })
            .OrderBy(s => ContainerActivities.Contains(s.Type, StringComparer.OrdinalIgnoreCase))
            .ThenBy(s => s.Start)
            .ToList();

    /// <summary>The failed actions of a Logic App run, root cause first (scopes that only report ActionFailed go last).</summary>
    public static IReadOnlyList<JobFailureStep> LogicAppFailures(IEnumerable<JsonElement> actions) =>
        actions
            .Select(a => (Name: Str(a, "name"), P: a.TryGetProperty("properties", out var p) ? p : default))
            .Where(a => Str(a.P, "status").Equals("Failed", StringComparison.OrdinalIgnoreCase))
            .Select(a =>
            {
                var error = a.P.ValueKind == JsonValueKind.Object && a.P.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;
                var code = Str(error, "code") is { Length: > 0 } c ? c : Str(a.P, "code");
                return new JobFailureStep(a.Name, "", NullIfEmpty(code), NullIfEmpty(Str(error, "message")), null) { Start = Time(Str(a.P, "startTime")) };
            })
            .OrderBy(s => s.Code == "ActionFailed")
            .ThenBy(s => s.Start)
            .ToList();

    /// <summary>Why a job that ran regularly has stopped running: what usually starts it, and what stops that.</summary>
    public static IReadOnlyList<KnownError> StoppedCauses(JobHealth job) => job.Kind == LogicApp
        ?
        [
            new("Trigger", "The workflow's trigger stopped firing: a recurrence that was changed, or an event trigger (queue, blob, HTTP) whose source has gone quiet or whose connection has expired. The trigger history in the portal shows whether it's still checking, and what it got."),
            new("Connection", "An API connection the trigger uses has expired or lost its consent: it shows as an error on the Logic App's API connections."),
            new("Caller", "If something calls it over HTTP, that caller has stopped (or now calls another URL)."),
        ]
        :
        [
            new("Trigger stopped", "The pipeline's trigger is stopped or was changed: triggers only run once started and published. Check Manage > Triggers in Data Factory Studio, including after a recent deployment (deployments often stop and restart triggers)."),
            new("Event source", "For a storage-event trigger, the files it waits for have stopped arriving, or the Event Grid subscription behind it is gone or failing."),
            new("Called elsewhere", "If another pipeline, Logic App or job starts it, that has stopped or failed first."),
        ];

    // ---------- Alerts ----------

    /// <summary>Resource Graph keeps fired alerts for 30 days.</summary>
    public const int MaxAlertDays = 30;

    /// <summary>Alerts that started since the time, plus any still firing (stateless alerts stay "Fired" until closed).</summary>
    public static string AlertsQuery(IReadOnlyList<Core.Model.CloudScope> scopes, DateTimeOffset since)
    {
        // Alerts on a whole subscription have no resource group, so a resource-group scope also takes those.
        var filters = scopes.Select(s => s.Kind switch
            {
                ScopeKinds.Subscription => $"subscriptionId =~ {ResourceGraph.Literal(s.Id)}",
                ScopeKinds.ResourceGroup when AzureScopes.SubscriptionIdOf(s) is { } sub && AzureScopes.ResourceGroupNameOf(s) is { } rg =>
                    $"(subscriptionId =~ {ResourceGraph.Literal(sub)} and (isempty(targetResourceGroup) or targetResourceGroup =~ {ResourceGraph.Literal(rg)}))",
                _ => null,
            })
            .OfType<string>().Distinct().ToList();
        var scope = filters.Count == 0 ? "false" : string.Join(" or ", filters);
        return $"""
            alertsmanagementresources
            | where type =~ 'microsoft.alertsmanagement/alerts'
            | extend e = properties.essentials
            | extend startDateTime = todatetime(e.startDateTime), monitorCondition = tostring(e.monitorCondition), alertState = tostring(e.alertState), targetResourceGroup = tostring(e.targetResourceGroup)
            | where {scope}
            | where startDateTime >= datetime({since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}) or (monitorCondition =~ 'Fired' and alertState !~ 'Closed')
            | project id, name, severity = tostring(e.severity), signalType = tostring(e.signalType), monitorService = tostring(e.monitorService),
                      monitorCondition, alertState, targetResource = tostring(e.targetResource), targetResourceName = tostring(e.targetResourceName),
                      targetResourceType = tostring(e.targetResourceType), targetResourceGroup, alertRule = tostring(e.alertRule),
                      startDateTime, lastModifiedDateTime = tostring(e.lastModifiedDateTime), resolvedDateTime = tostring(e.monitorConditionResolvedDateTime),
                      description = tostring(e.description), context = properties.context
            | order by startDateTime desc
            """.Replace("\r", "");
    }

    public static IReadOnlyList<CloudAlert> ParseAlerts(string json, string environment)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind != JsonValueKind.Array ? [] : doc.RootElement.EnumerateArray().Select(r => Alert(r, environment)).OfType<CloudAlert>().ToList();
    }

    public static CloudAlert? Alert(JsonElement row, string environment)
    {
        var id = Str(row, "id");
        if (id.Length == 0 || TimeOf(row, "startDateTime") is not { } start)
            return null;
        var context = row.TryGetProperty("context", out var c) ? c.ValueKind switch
        {
            JsonValueKind.String => c.GetString() ?? "",
            JsonValueKind.Object or JsonValueKind.Array => c.GetRawText(),
            _ => "",
        } : "";
        var parsed = ParseContext(context);
        var (severity, service, signal, rule) = (Str(row, "severity"), Str(row, "monitorService"), Str(row, "signalType"), Str(row, "alertRule"));
        return new CloudAlert(ProviderNames.Azure, id, Str(row, "name"), SeverityOf(severity), severity, service, Str(row, "monitorCondition"), Str(row, "alertState"), start)
        {
            TargetId = Str(row, "targetResource"),
            TargetName = Str(row, "targetResourceName"),
            TargetType = Str(row, "targetResourceType"),
            TargetGroup = Str(row, "targetResourceGroup"),
            Rule = rule,
            LastModified = TimeOf(row, "lastModifiedDateTime"),
            Resolved = TimeOf(row, "resolvedDateTime"),
            Description = Str(row, "description"),
            Summary = Summary(parsed),
            KindExplanation = Explain(service, signal),
            Query = parsed.Query,
            Context = ContextText(context),
            Url = $"https://portal.azure.com/#view/Microsoft_Azure_Monitoring_Alerts/AlertDetails.ReactView/alertId~/{Uri.EscapeDataString(id)}",
            RuleUrl = rule.Length > 0 ? Portal(rule, "overview") : null,
            ResultsUrl = parsed.ResultsLink,
            EnvironmentName = environment,
        };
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

    /// <summary>One metric criterion of a metric alert (or the measured value of a log alert).</summary>
    public sealed record AlertCriterion(string Metric, double? Value, string Operator, string Threshold, string Aggregation);

    /// <summary>What could be read cheaply from an alert's context.</summary>
    public sealed record AlertContext
    {
        public IReadOnlyList<AlertCriterion> Metrics { get; init; } = [];
        public string? Query { get; init; }
        public double? Result { get; init; }
        public string? Operator { get; init; }
        public string? Threshold { get; init; }
        public string? WindowSize { get; init; }
        public string? ResultsLink { get; init; }
        public string? OperationName { get; init; }
        public string? Status { get; init; }
        public string? Caller { get; init; }
        public string? Detection { get; init; }

        public bool IsEmpty => Metrics.Count == 0 && Query is null && Result is null && OperationName is null && Detection is null && Status is null;
    }

    private const int MaxDepth = 8;

    /// <summary>
    /// Reads the useful bits of an alert's context: metric criteria, a log alert's query, result and results link, an
    /// activity log alert's operation, status and caller, a smart detector's summary. Shapes vary by alert type and schema
    /// version, so it looks for known field names at any depth.
    /// </summary>
    public static AlertContext ParseContext(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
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
            Operator = NullIfEmpty(logCriterion?.Operator ?? "") ?? (query is not null ? Text("operator") : null),
            Threshold = NullIfEmpty(logCriterion?.Threshold ?? "") ?? (query is not null ? Text("threshold") : null),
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
                found.TryAdd(p.Name, p.Value); // shallowest first wins
        }
    }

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

    // ---------- Helpers ----------

    /// <summary>An ISO 8601 duration as ARM returns it ("PT1M", "P14D"); null when empty or unreadable.</summary>
    public static TimeSpan? IsoDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            return XmlConvert.ToTimeSpan(text);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }
    }

    public static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    private static DateTimeOffset? TimeOf(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Time(v.GetString()) : null;

    internal static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long Count(JsonElement o, string n) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(n, out var v) && v.TryGetInt64(out var x) ? x : 0;

    private static bool Flag(JsonElement o, string n) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;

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

    private static string Num(double value) =>
        value.ToString(Math.Abs(value) >= 100 || value == Math.Floor(value) ? "#,##0.##" : "0.###", CultureInfo.InvariantCulture);

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
