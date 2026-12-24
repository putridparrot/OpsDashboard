using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Plugins.Azure.Tests;

public class LogQueryErrorKnowledgeTests
{
    private static List<KnownError> Known(string text) => new LogQueryErrorKnowledge().Known(text).ToList();

    [Theory]
    [InlineData("Query could not be parsed at 'summarize' on line [3,1] (The request had some invalid properties)", "KQL syntax error")]
    [InlineData("'where' operator: Failed to resolve scalar expression named 'resultcode' (The request had some invalid properties)", "Unknown column 'resultcode'")]
    [InlineData("Failed to resolve table or column expression named 'AzureDiagnostics'", "Unknown table 'AzureDiagnostics'")]
    [InlineData("Unknown function: 'countIf'.", "Unknown function")]
    [InlineData("Cannot compare values of types string and long. Try adding explicit casts", "Type mismatch")]
    [InlineData("The provided credentials have insufficient access to perform the requested operation (InsufficientAccessError)", "No read access to the logs")]
    [InlineData("Service request failed.\nStatus: 403 (Forbidden)\nErrorCode: InsufficientAccessError", "No read access to the logs")]
    [InlineData("The resource could not be found. (PathNotFoundError)", "Logs resource not found")]
    [InlineData("Too many requests. ThrottledError", "Query throttled")]
    [InlineData("PartialError: Query result set has exceeded the internal record count limit 500000", "Hit a result limit")]
    [InlineData("Query execution has resulted in error (E_LOW_MEMORY_CONDITION)", "Query ran out of memory")]
    [InlineData("GatewayTimeout: Query timed out", "Query timed out")]
    public void Explains_query_errors(string error, string code) =>
        Assert.Contains(Known(error), k => k.Code == code && k.Meaning.Length > 0);

    [Fact]
    public void A_general_semantic_error_is_only_explained_when_nothing_more_specific_is()
    {
        Assert.Contains(Known("A semantic error occurred. SEM0001"), k => k.Code == "KQL semantic error");
        var specific = Known("Failed to resolve scalar expression named 'x' (A semantic error occurred. SEM0100)");
        Assert.DoesNotContain(specific, k => k.Code == "KQL semantic error");
        Assert.Contains(specific, k => k.Code == "Unknown column 'x'");
    }

    [Fact]
    public void The_cross_resource_hint_only_shows_when_access_or_a_name_failed()
    {
        Assert.Contains(Known("app('shop-ai').requests: InsufficientAccessError"), k => k.Code == "Cross-resource query");
        Assert.DoesNotContain(Known("app('shop-ai').requests: Query timed out"), k => k.Code == "Cross-resource query");
    }

    [Theory]
    [InlineData("Something odd happened")]
    [InlineData("The operation was canceled.")]
    [InlineData("Response status code does not indicate success: 403 (Forbidden).")]
    public void Nothing_is_claimed_for_errors_that_are_not_about_a_query(string text) => Assert.Empty(Known(text));

    [Fact]
    public void A_failed_sql_call_is_read_through_its_error_number_and_host()
    {
        var call = new CallRecord
        {
            ItemType = "dependency", DependencyType = "SQL", Name = "orders-sql-dev.database.windows.net | ordersdb", Target = "orders-sql-dev.database.windows.net | ordersdb",
            ResultCode = "40613", Failed = true,
        };

        var d = ErrorInsights.Diagnose(CallErrors.Text(call), [new AzureErrorKnowledge(), new TelemetryErrorKnowledge()]);

        Assert.Contains(d.Known, k => k.Code == "SQL 40613");
        var dep = Assert.Single(d.Dependencies);
        Assert.Equal(("orders-sql-dev.database.windows.net", "Azure SQL"), (dep.Host, dep.Service));
    }
}
