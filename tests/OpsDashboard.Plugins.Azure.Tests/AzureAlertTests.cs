using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class AzureAlertTests
{
    private const string Sub = "11111111-1111-1111-1111-111111111111";

    [Theory]
    [InlineData("Sev0", Severity.Critical)]
    [InlineData("Sev1", Severity.Error)]
    [InlineData("Sev2", Severity.Warning)]
    [InlineData("Sev3", Severity.Warning)]
    [InlineData("Sev4", Severity.Info)]
    [InlineData("sev1", Severity.Error)]
    [InlineData("", Severity.Warning)]
    public void Azure_severity_maps_to_the_apps(string azure, Severity expected) =>
        Assert.Equal(expected, AzureAlertRules.SeverityOf(azure));

    [Fact]
    public void Query_covers_subscriptions_whole_and_resource_groups_with_subscription_wide_alerts()
    {
        var kql = AzureAlertRules.Query([AzureScopes.Subscription(Sub), AzureScopes.ResourceGroup(Sub, "rg-o'prod")], TimeSpan.FromDays(7));

        Assert.Contains("microsoft.alertsmanagement/alerts", kql);
        Assert.Contains($"subscriptionId =~ '{Sub}'", kql);
        Assert.Contains(@"(isempty(targetResourceGroup) or targetResourceGroup =~ 'rg-o\'prod')", kql);
        Assert.Contains("ago(168h)", kql);
        Assert.Contains("monitorCondition =~ 'Fired' and alertState !~ 'Closed'", kql);
        Assert.DoesNotContain("\r", kql);
        Assert.Contains("| where false", AzureAlertRules.Query([], TimeSpan.FromDays(1)));
    }

    [Fact]
    public void Rows_become_alerts_with_what_they_found()
    {
        var json = """
            [{"id":"/subscriptions/SUB/providers/Microsoft.AlertsManagement/alerts/abc","name":"Gateway timeouts","severity":"Sev1",
              "signalType":"Log","monitorService":"Log Alerts V2","monitorCondition":"Fired","alertState":"New",
              "targetResource":"/subscriptions/SUB/resourceGroups/rg/providers/microsoft.insights/components/orders-prod-insights",
              "targetResourceName":"orders-prod-insights","targetResourceType":"microsoft.insights/components",
              "alertRule":"/subscriptions/SUB/resourceGroups/rg/providers/microsoft.insights/scheduledqueryrules/gw-timeout",
              "startDateTime":"2026-11-02T09:00:00Z","resolvedDateTime":"","description":"Gateway returned 504",
              "context":{"condition":{"windowSize":"PT5M","allOf":[{"searchQuery":"requests | where resultCode == '504'","operator":"GreaterThan","threshold":"0","metricValue":14,
                "linkToFilteredSearchResultsUI":"https://portal.azure.com/filtered"}]}}},
             {"id":"","name":"no id"}]
            """.Replace("SUB", Sub);

        var alert = Assert.Single(AzureAlertRules.Parse(json));

        Assert.Equal((Severity.Error, "Sev1", true, true), (alert.Severity, alert.SeverityLabel, alert.Fired, alert.StillFiring));
        Assert.Equal("orders-prod-insights", alert.TargetDisplay);
        Assert.Equal("Query result 14, threshold > 0", alert.ConditionSummary);
        Assert.Equal("requests | where resultCode == '504'", alert.Query);
        Assert.Equal("https://portal.azure.com/filtered", alert.ResultsLink);
        Assert.Contains("KQL query", alert.KindExplanation);
        Assert.Contains(Uri.EscapeDataString(alert.Id), alert.Link);
        Assert.Null(alert.Resolved);
    }

    private const string MetricContext = """
        {
          "conditionType": "SingleResourceMultipleMetricCriteria",
          "context": { "condition": { "windowSize": "PT5M", "allOf": [
            { "metricName": "Percentage CPU", "operator": "GreaterThan", "threshold": "80", "timeAggregation": "Average", "metricValue": 92.5 } ] } }
        }
        """;

    [Fact]
    public void Reads_a_metric_alerts_value_and_threshold()
    {
        var c = AzureAlertRules.ParseContext(MetricContext);

        var m = Assert.Single(c.Metrics);
        Assert.Equal(("Percentage CPU", (double?)92.5, "GreaterThan", "80", "Average"), (m.Metric, m.Value, m.Operator, m.Threshold, m.Aggregation));
        Assert.Null(c.Query);
        Assert.Equal("PT5M", c.WindowSize);
        Assert.Equal("Percentage CPU (Average) was 92.5, threshold > 80", AzureAlertRules.Summary(c));
    }

    [Fact]
    public void Reads_a_classic_log_alert() =>
        Assert.Equal("Query result 3, threshold > 0", AzureAlertRules.Summary(AzureAlertRules.ParseContext(
            """{ "SearchQuery": "Event | where EventLevelName == 'Error'", "ResultCount": 3, "LinkToSearchResults": "https://portal.azure.com/x", "Threshold": 0, "Operator": "GreaterThan" }""")));

    [Fact]
    public void Reads_an_activity_log_operation() =>
        Assert.Equal("Operation Microsoft.Compute/virtualMachines/delete (Succeeded) by ops@contoso.com", AzureAlertRules.Summary(AzureAlertRules.ParseContext(
            """{ "caller": "ops@contoso.com", "operationName": "Microsoft.Compute/virtualMachines/delete", "status": "Succeeded" }""")));

    [Fact]
    public void Reads_context_kept_as_a_json_string() =>
        Assert.Single(AzureAlertRules.ParseContext(System.Text.Json.JsonSerializer.Serialize(MetricContext)).Metrics);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    public void Empty_or_odd_context_reads_as_nothing(string? json)
    {
        var c = AzureAlertRules.ParseContext(json);

        Assert.True(c.IsEmpty);
        Assert.Equal("", AzureAlertRules.Summary(c));
    }

    [Fact]
    public void Context_text_is_cut_short()
    {
        var text = AzureAlertRules.ContextText(MetricContext, 50);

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
        Assert.Contains(expected, AzureAlertRules.Explain(service, signal));
}
