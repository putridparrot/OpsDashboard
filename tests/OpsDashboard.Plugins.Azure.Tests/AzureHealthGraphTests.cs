using System.Text.Json;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Pipelines;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure.Tests;

public class AzureExpiryParsingTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Vault_items_carry_their_expiry_and_a_link_but_disabled_and_managed_ones_are_skipped()
    {
        var exp = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var item = AzureHealthGraph.VaultItem(Json("""{"id":"https://kv-prod.vault.azure.net/secrets/DbPassword","attributes":{"enabled":true,"exp":""" + exp + "}}"),
            AzureHealthGraph.KeyVaultSecret, "kv-prod", "/subscriptions/s/resourceGroups/rg/providers/Microsoft.KeyVault/vaults/kv-prod", "");

        Assert.NotNull(item);
        Assert.Equal(("DbPassword", "kv-prod", "Key Vault secret"), (item.Name, item.Container, item.Kind));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), item.ExpiresAt);
        Assert.EndsWith("/secrets", item.Url);
        Assert.Equal(ProviderNames.Azure, item.Provider);

        Assert.Null(AzureHealthGraph.VaultItem(Json("""{"id":"https://kv/secrets/Old","attributes":{"enabled":false,"exp":1}}"""), AzureHealthGraph.KeyVaultSecret, "kv", "/id", ""));
        Assert.Null(AzureHealthGraph.VaultItem(Json("""{"id":"https://kv/secrets/Cert","managed":true,"attributes":{"exp":1}}"""), AzureHealthGraph.KeyVaultSecret, "kv", "/id", ""));
        Assert.Null(AzureHealthGraph.VaultItem(Json("""{"id":"https://kv/secrets/NoDate","attributes":{}}"""), AzureHealthGraph.KeyVaultSecret, "kv", "/id", "")!.ExpiresAt);
    }

    [Fact]
    public void App_registrations_list_each_secret_and_certificate()
    {
        var items = AzureHealthGraph.AppCredentials(Json("""
            {"appId":"a1","displayName":"deploy-app",
             "passwordCredentials":[{"displayName":"ci","keyId":"11111111-2222","endDateTime":"2026-12-24T10:00:00Z"}],
             "keyCredentials":[{"displayName":null,"keyId":"abcdef123456","endDateTime":"2027-01-01T00:00:00Z"}]}
            """)).ToList();

        Assert.Equal(2, items.Count);
        Assert.Equal(("App registration secret", "ci", "deploy-app"), (items[0].Kind, items[0].Name, items[0].Container));
        Assert.Equal("abcdef12", items[1].Name);
        Assert.Contains("/appId/a1", items[0].Url);
    }
}

public class AzureServiceBusParsingTests
{
    [Fact]
    public void Reads_counts_size_and_the_settings_that_explain_problems()
    {
        using var doc = JsonDocument.Parse("""
            {"name":"orders","properties":{"countDetails":{"activeMessageCount":12,"deadLetterMessageCount":3,"scheduledMessageCount":1,"transferDeadLetterMessageCount":0},
             "sizeInBytes":1048576,"maxSizeInMegabytes":1024,"accessedAt":"2026-12-23T09:00:00Z","status":"Active","maxDeliveryCount":3,
             "lockDuration":"PT30S","defaultMessageTimeToLive":"P14D","deadLetteringOnMessageExpiration":true,"requiresSession":false}}
            """);
        const string ns = "/subscriptions/s/resourceGroups/rg-msg/providers/Microsoft.ServiceBus/namespaces/sb-prod";

        var e = AzureHealthGraph.Entity(doc.RootElement, "sb-prod", ns, "prod", "Queue", "orders");

        Assert.Equal((12L, 3L, 1L), (e.Active, e.DeadLetter, e.Scheduled));
        Assert.Equal(1024L * 1024 * 1024, e.MaxSizeBytes);
        Assert.Equal(3, e.MaxDeliveryCount);
        Assert.Equal(TimeSpan.FromSeconds(30), e.LockDuration);
        Assert.Equal(TimeSpan.FromDays(14), e.DefaultTimeToLive);
        Assert.True(e.DeadLetterOnExpiration);
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero), e.LastAccessed);
        Assert.Equal("az servicebus queue show -g rg-msg --namespace-name sb-prod -n orders --query countDetails", e.Command);
        Assert.EndsWith("/queues/orders", e.Url);
    }

    [Fact]
    public void Subscriptions_are_named_topic_slash_subscription_with_their_own_command()
    {
        using var doc = JsonDocument.Parse("""{"properties":{}}""");
        var e = AzureHealthGraph.Entity(doc.RootElement, "sb", "/subscriptions/s/resourceGroups/rg/providers/Microsoft.ServiceBus/namespaces/sb", "", "Subscription", "events/audit");

        Assert.Contains("--topic-name events -n audit", e.Command);
        Assert.EndsWith("/topics/events/subscriptions/audit", e.Url);
        Assert.Equal("Active", e.Status);
    }

    [Fact]
    public void Iso_durations_from_arm_are_read()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), AzureHealthGraph.IsoDuration("PT1M"));
        Assert.Equal(TimeSpan.FromDays(14), AzureHealthGraph.IsoDuration("P14D"));
        Assert.Null(AzureHealthGraph.IsoDuration(""));
        Assert.Null(AzureHealthGraph.IsoDuration("soon"));
    }
}

public class AzureJobParsingTests
{
    private static List<JsonElement> Items(string json) => JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    [Fact]
    public void Logic_app_and_data_factory_runs_are_read_with_their_errors_and_links()
    {
        var logic = AzureHealthGraph.LogicAppRun(Items("""
            [{"name":"run-1","properties":{"status":"Failed","startTime":"2026-12-23T08:00:00Z","endTime":"2026-12-23T08:01:00Z","error":{"code":"ActionFailed","message":"An action failed."}}}]
            """)[0], "la-orders", "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Logic/workflows/la-orders", "")!;
        var adf = AzureHealthGraph.PipelineRun(Items("""
            [{"runId":"r-9","pipelineName":"LoadOrders","status":"Succeeded","runStart":"2026-12-23T07:00:00Z","runEnd":"2026-12-23T07:05:00Z","message":""}]
            """)[0], "adf-prod", "/subscriptions/s/resourceGroups/rg/providers/Microsoft.DataFactory/factories/adf-prod", "")!;

        Assert.True(logic.Failed);
        Assert.Equal(("An action failed.", "ActionFailed", "run-1"), (logic.Message, logic.ErrorCode, logic.RunId));
        Assert.Equal(("LoadOrders", "adf-prod", "Data Factory"), (adf.Name, adf.Resource, adf.Kind));
        Assert.Null(adf.Message);
        Assert.Contains("pipelineruns/r-9", adf.Url);
        Assert.Null(AzureHealthGraph.PipelineRun(Items("""[{"runId":"x"}]""")[0], "f", "/f", ""));
    }

    [Fact]
    public void Activity_failures_put_the_inner_activity_before_the_ones_that_only_wrap_it()
    {
        var steps = AzureHealthGraph.ActivityFailures(Items("""
            [{"activityName":"Run child","activityType":"ExecutePipeline","status":"Failed","activityRunStart":"2026-12-23T08:00:00Z","error":{"errorCode":"2011","message":"child failed","failureType":"UserError"}},
             {"activityName":"Copy","activityType":"Copy","status":"Failed","activityRunStart":"2026-12-23T08:01:00Z","error":{"errorCode":"2200","message":"Column 'Total' not found.","failureType":"UserError"}},
             {"activityName":"Lookup","activityType":"Lookup","status":"Succeeded"}]
            """));

        Assert.Equal(["Copy", "Run child"], steps.Select(s => s.Name));
        Assert.Equal(("2200", "UserError"), (steps[0].Code, steps[0].FailureType));
    }

    [Fact]
    public void Logic_app_failures_put_the_failed_action_before_the_scope_that_reports_ActionFailed()
    {
        var steps = AzureHealthGraph.LogicAppFailures(Items("""
            [{"name":"Try","properties":{"status":"Failed","code":"ActionFailed","startTime":"2026-12-23T08:00:00Z"}},
             {"name":"Call_API","properties":{"status":"Failed","startTime":"2026-12-23T08:00:05Z","error":{"code":"Unauthorized","message":""}}}]
            """));

        Assert.Equal(["Call_API", "Try"], steps.Select(s => s.Name));
        Assert.StartsWith("Action Call_API failed, error code Unauthorized", steps[0].Text);
    }

    [Fact]
    public void A_job_that_stopped_running_points_at_its_trigger()
    {
        var now = DateTimeOffset.UtcNow;
        var adf = new JobHealth("Data Factory", "adf", "Load", "prod", [new JobRun("Data Factory", "adf", "Load", "Succeeded", now.AddDays(-1), "prod")]);
        var logic = adf with { Kind = AzureHealthGraph.LogicApp };

        Assert.Contains("Trigger stopped", AzureHealthGraph.StoppedCauses(adf).Select(c => c.Code));
        Assert.Contains("Connection", AzureHealthGraph.StoppedCauses(logic).Select(c => c.Code));
    }

    [Fact]
    public void The_run_query_body_is_a_read_of_run_history_newest_first()
    {
        var body = AzureHealthGraph.PipelineRunsBody(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero), null);

        Assert.Contains("\"lastUpdatedAfter\":\"2026-12-20T00:00:00", body);
        Assert.Contains("\"order\":\"DESC\"", body);
    }
}

public class AzureAlertParsingTests
{
    private const string MetricContext = """
        {
          "conditionType": "SingleResourceMultipleMetricCriteria",
          "context": {
            "condition": {
              "windowSize": "PT5M",
              "allOf": [
                { "metricName": "Percentage CPU", "metricNamespace": "Microsoft.Compute/virtualMachines", "operator": "GreaterThan",
                  "threshold": "80", "timeAggregation": "Average", "dimensions": [], "metricValue": 92.5 }
              ]
            }
          }
        }
        """;

    private const string LogV2Context = """
        {
          "condition": {
            "windowSize": "PT5M",
            "allOf": [
              { "searchQuery": "requests | where resultCode == '504'", "metricMeasureColumn": null, "operator": "GreaterThan", "threshold": "0",
                "timeAggregation": "Count", "dimensions": [], "metricValue": 14,
                "failingPeriods": { "numberOfEvaluationPeriods": 1, "minFailingPeriodsToAlert": 1 },
                "linkToSearchResultsUI": "https://portal.azure.com/all", "linkToFilteredSearchResultsUI": "https://portal.azure.com/filtered" }
            ]
          }
        }
        """;

    [Theory]
    [InlineData("Sev0", Severity.Critical)]
    [InlineData("Sev1", Severity.Error)]
    [InlineData("Sev2", Severity.Warning)]
    [InlineData("Sev3", Severity.Warning)]
    [InlineData("Sev4", Severity.Info)]
    [InlineData("sev1", Severity.Error)]
    [InlineData("", Severity.Warning)]
    public void Maps_azure_severity(string azure, Severity expected) =>
        Assert.Equal(expected, AzureHealthGraph.SeverityOf(azure));

    [Fact]
    public void Reads_a_metric_alerts_value_and_threshold()
    {
        var c = AzureHealthGraph.ParseContext(MetricContext);

        var m = Assert.Single(c.Metrics);
        Assert.Equal(("Percentage CPU", (double?)92.5, "GreaterThan", "80", "Average"), (m.Metric, m.Value, m.Operator, m.Threshold, m.Aggregation));
        Assert.Null(c.Query);
        Assert.Equal("PT5M", c.WindowSize);
        Assert.Equal("Percentage CPU (Average) was 92.5, threshold > 80", AzureHealthGraph.Summary(c));
    }

    [Fact]
    public void Reads_a_log_alerts_query_result_and_link()
    {
        var c = AzureHealthGraph.ParseContext(LogV2Context);

        Assert.Empty(c.Metrics);
        Assert.Equal("requests | where resultCode == '504'", c.Query);
        Assert.Equal(14d, c.Result);
        Assert.Equal("https://portal.azure.com/filtered", c.ResultsLink);
        Assert.Equal("Query result 14, threshold > 0", AzureHealthGraph.Summary(c));
    }

    [Fact]
    public void Reads_a_classic_log_alert_and_an_activity_log_operation()
    {
        var classic = AzureHealthGraph.ParseContext("""{ "SearchQuery": "Event | where EventLevelName == 'Error'", "ResultCount": 3, "LinkToSearchResults": "https://portal.azure.com/x", "Threshold": 0, "Operator": "GreaterThan" }""");
        var activity = AzureHealthGraph.ParseContext("""{ "caller": "automation@example.com", "operationName": "Microsoft.Compute/virtualMachines/delete", "status": "Succeeded" }""");

        Assert.Equal("Query result 3, threshold > 0", AzureHealthGraph.Summary(classic));
        Assert.Equal("Operation Microsoft.Compute/virtualMachines/delete (Succeeded) by automation@example.com", AzureHealthGraph.Summary(activity));
    }

    [Fact]
    public void Reads_context_kept_as_a_json_string() =>
        Assert.Single(AzureHealthGraph.ParseContext(JsonSerializer.Serialize(MetricContext)).Metrics);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    public void Empty_or_odd_context_reads_as_nothing(string? json)
    {
        var c = AzureHealthGraph.ParseContext(json);

        Assert.True(c.IsEmpty);
        Assert.Equal("", AzureHealthGraph.Summary(c));
    }

    [Fact]
    public void Context_text_is_cut_short()
    {
        var text = AzureHealthGraph.ContextText(LogV2Context, 50);

        Assert.True(text.Length <= 51);
        Assert.EndsWith("…", text);
    }

    [Theory]
    [InlineData("Log Alerts V2", "Log", "KQL query")]
    [InlineData("Platform", "Metric", "metric crossed")]
    [InlineData("SmartDetector", "Unknown", "Failure Anomalies")]
    [InlineData("ActivityLog Administrative", "Activity Log", "Azure operation")]
    [InlineData("ActivityLog Autoscale", "Activity Log", "autoscale")]
    [InlineData("ServiceHealth", "Activity Log", "Service Health")]
    [InlineData("Resource Health", "Activity Log", "Resource Health")]
    [InlineData("Azure Site Recovery", "Unknown", "replication")]
    [InlineData("Prometheus", "Metric", "PromQL")]
    [InlineData("Zabbix", "Unknown", "from Zabbix")]
    public void Explains_each_kind_of_alert(string service, string signal, string expected) =>
        Assert.Contains(expected, AzureHealthGraph.Explain(service, signal));

    [Fact]
    public void A_row_becomes_an_alert_with_its_summary_links_and_query()
    {
        const string rule = "/subscriptions/s1/resourceGroups/rg-mon/providers/microsoft.insights/scheduledqueryrules/gateway-timeout";
        var row = JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object?>
            {
                ["id"] = "/subscriptions/s1/providers/Microsoft.AlertsManagement/alerts/abc",
                ["name"] = "Gateway timeouts", ["severity"] = "Sev1", ["signalType"] = "Log", ["monitorService"] = "Log Alerts V2",
                ["monitorCondition"] = "Fired", ["alertState"] = "New", ["targetResource"] = "/subscriptions/s1/resourceGroups/rg/providers/microsoft.insights/components/ai-prod",
                ["targetResourceName"] = "ai-prod", ["alertRule"] = rule, ["startDateTime"] = "2026-12-23T08:00:00Z",
                ["context"] = JsonDocument.Parse(LogV2Context).RootElement,
            },
        });

        var alert = Assert.Single(AzureHealthGraph.ParseAlerts(row, "prod"));

        Assert.Equal((Severity.Error, "Sev1", true), (alert.Severity, alert.ProviderSeverity, alert.IsFiring));
        Assert.Equal("Query result 14, threshold > 0", alert.Summary);
        Assert.Equal("requests | where resultCode == '504'", alert.Query);
        Assert.Equal($"https://portal.azure.com/#@/resource{rule}/overview", alert.RuleUrl);
        Assert.Equal("https://portal.azure.com/filtered", alert.ResultsUrl);
        Assert.Contains(Uri.EscapeDataString(alert.Id), alert.Url);
        Assert.Contains("KQL query", alert.KindExplanation);
    }

    [Fact]
    public void The_query_takes_whole_subscription_alerts_with_a_resource_group_scope()
    {
        var kql = AzureHealthGraph.AlertsQuery(
            [AzureScopes.Subscription("s1"), AzureScopes.ResourceGroup("s2", "rg-o'shared")], new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero));

        Assert.Contains("subscriptionId =~ 's1'", kql);
        Assert.Contains("isempty(targetResourceGroup) or targetResourceGroup =~ 'rg-o\\'shared'", kql);
        Assert.Contains("datetime(2026-12-16T00:00:00Z)", kql);
        Assert.Contains("monitorCondition =~ 'Fired' and alertState !~ 'Closed'", kql);
    }
}

public class AzureHealthKnowledgeTests
{
    private static List<string> Codes(string text) => new AzureHealthKnowledge().Known(text).Select(k => k.Code).ToList();

    [Fact]
    public void Data_factory_messages_name_the_failing_activity_and_the_copy_error()
    {
        var codes = Codes("Operation on target Copy orders failed: ErrorCode=UserErrorFailedToConnectToSqlServer, error code 2200 (UserError)");

        Assert.Contains("Failing activity", codes);
        Assert.Contains("UserErrorFailedToConnectToSqlServer", codes);
        Assert.Contains("ADF 2200", codes);
        Assert.Contains("UserError", codes);
    }

    [Fact]
    public void Web_activity_errors_and_an_offline_self_hosted_runtime_are_recognised()
    {
        Assert.Contains("ADF 2108", Codes("Activity CallApi (WebActivity) failed, error code 2108 (UserError): Error calling the endpoint."));
        Assert.Contains("Self-hosted IR offline", Codes("The Self-hosted Integration Runtime 'shir-01' is offline."));
    }

    [Fact]
    public void Logic_app_codes_are_recognised()
    {
        Assert.Contains("Unauthorized", Codes("Action Call_API failed, error code Unauthorized"));
        Assert.Contains("ActionFailed", Codes("Action Try failed, error code ActionFailed"));
        Assert.Contains("InvalidTemplate", Codes("InvalidTemplate. Unable to process template language expressions in action 'Parse' inputs."));
        Assert.Contains("Throttled (429)", Codes("Action Send failed, error code TooManyRequests: Rate limit is exceeded."));
    }

    [Fact]
    public void Key_vault_firewall_and_tls_errors_are_explained()
    {
        Assert.Contains("ForbiddenByFirewall", Codes("403: Client address is not authorized and caller is not a trusted service. (Forbidden, ForbiddenByFirewall)"));
        Assert.Contains("No answer", Codes("api.example.com: couldn't connect (no answer within 10 seconds)"));
        Assert.Contains("Handshake cut off", Codes("Received an unexpected EOF or 0 bytes from the transport stream."));
        Assert.Contains("Name mismatch", Codes("certificate isn't valid for old.example.com"));
        Assert.Contains("Untrusted chain", Codes("certificate isn't trusted (chain error)"));
    }

    [Fact]
    public void Plain_text_has_nothing_to_explain()
    {
        Assert.Empty(Codes("Everything went fine."));
        Assert.Empty(Codes(""));
    }

    [Fact]
    public void Arm_error_messages_keep_their_codes() =>
        Assert.Equal("Client address is not authorized. (Forbidden, ForbiddenByFirewall)",
            ArmHttp.ErrorMessage("""{"error":{"code":"Forbidden","message":"Client address is not authorized.","innererror":{"code":"ForbiddenByFirewall"}}}"""));
}
