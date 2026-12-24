using System.Globalization;
using System.Text.Json;
using System.Xml;
using OpsDashboard.Core.Expiry;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Messaging;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Pipelines;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Pure parts of reading Azure for expiry, Service Bus, background jobs: queries, URLs and turning Azure's JSON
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
