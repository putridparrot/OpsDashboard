using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class AzureErrorKnowledgeTests
{
    private static readonly IReadOnlyList<IErrorKnowledge> Azure = [new AzureErrorKnowledge()];

    [Fact]
    public void Reads_the_exception_its_own_code_location_and_the_azure_service_it_was_reaching()
    {
        // A CronJob pod that couldn't reach its Redis cache.
        var d = ErrorInsights.DiagnoseLines([
            "info: Program[0]",
            "      Connected to Redis endpoints: Unspecified/orders-cache-dev.westeurope.redis.azure.net:10000",
            "Unhandled exception. StackExchange.Redis.RedisConnectionException: The message timed out in the backlog attempting to send because no connection became available (5000ms) - Last Connection Exception: It was not possible to connect to the redis server(s) orders-cache-dev.westeurope.redis.azure.net:10000/Interactive. ConnectTimeout, command=SET, timeout: 5000, serverEndpoint: orders-cache-dev.westeurope.redis.azure.net:10000 (Please take a look at this article for some common client-side issues that can cause timeouts: https://stackexchange.github.io/StackExchange.Redis/Timeouts)",
            " ---> StackExchange.Redis.RedisConnectionException: It was not possible to connect to the redis server(s) orders-cache-dev.westeurope.redis.azure.net:10000/Interactive. ConnectTimeout",
            "   --- End of inner exception stack trace ---",
            "   at StackExchange.Redis.ConnectionMultiplexer.ExecuteAsyncImpl[T](Message message)",
            "   at Contoso.Distributed.RedisLockProvider.AcquireAsync(String lockKey, String ownerId, CancellationToken cancellationToken)",
            "   at Program.<Main>$(String[] args) in /src/Contoso.Orders.Cleanup/Program.cs:line 43",
        ], Azure)!;

        Assert.Equal("Program.cs line 43, in Program.<Main>$", d.Location);
        Assert.Equal(FailureKind.Timeout, d.Kind);
        var dep = Assert.Single(d.Dependencies); // the docs link in the message isn't a dependency
        Assert.Equal(("orders-cache-dev.westeurope.redis.azure.net", 10000, "Azure Managed Redis", "microsoft.cache/redisenterprise", "orders-cache-dev", ProviderNames.Azure),
            (dep.Host, dep.Port, dep.Service, dep.ResourceType, dep.ResourceName, dep.Provider));
        Assert.Contains("private endpoint", ErrorInsights.Advice(d.Kind, dep));
    }

    [Theory]
    [InlineData("AADSTS7000222: The provided client secret keys for app 'x' are expired.", "AADSTS7000222")]
    [InlineData("The client 'x' with object id 'y' does not have authorization to perform action 'Microsoft.ServiceBus/namespaces/queues/read' (Code: AuthorizationFailed)", "AuthorizationFailed")]
    [InlineData("Azure.Messaging.ServiceBus.ServiceBusException: The lock supplied is invalid. (MessageLockLost)", "MessageLockLost")]
    [InlineData("Query failed: InsufficientAccessError: The user doesn't have access", "InsufficientAccessError")]
    [InlineData("WorkspaceNotFoundError: The workspace could not be found", "WorkspaceNotFoundError")]
    [InlineData("DefaultAzureCredential failed to retrieve a token. Please run 'az login' to set up account.", "Sign-in needed")]
    public void Recognises_azure_codes(string text, string code) =>
        Assert.Contains(ErrorInsights.Known(text, Azure), k => k.Code == code && k.Meaning.Length > 20);

    [Fact]
    public void Sign_in_and_docs_hosts_are_not_dependencies_but_azure_services_under_azure_com_are()
    {
        var deps = ErrorInsights.Dependencies("AADSTS50173 at login.microsoftonline.com; see https://aka.ms/x; calling pg-orders.postgres.database.azure.com:5432", Azure);

        Assert.Equal(["pg-orders.postgres.database.azure.com"], deps.Select(d => d.Host));
    }

    [Fact]
    public void Hosts_in_urls_are_dependencies_but_path_segments_and_docs_links_are_not()
    {
        var deps = ErrorInsights.Dependencies("GET https://storders.blob.core.windows.net/exports/a.csv failed; see https://aka.ms/storage-errors; path /x.example.com/y", Azure);

        Assert.Equal(["storders.blob.core.windows.net"], deps.Select(d => d.Host));
    }

    [Fact]
    public void A_failing_health_check_on_app_service_is_explained_once_and_its_host_found()
    {
        var d = ErrorWording.Diagnose(ErrorWording.HealthCheckText("https://orders.azurewebsites.net/health", 503, """503: {"status":"Unhealthy"}"""), Azure);

        Assert.Single(d.Known, k => k.Code == "HTTP 503");
        Assert.Equal("App Service", Assert.Single(d.Dependencies).Service);
    }

    [Fact]
    public void The_fallback_rule_names_the_azure_service()
    {
        var engine = new ExplanationEngine([.. CommonRules.All, .. AzureRules.All, new ErrorInsightRule(Azure)]);

        var why = engine.Explain(new InvalidOperationException("Timed out connecting to orders-db.database.windows.net:1433"), "Saving an order");

        Assert.Equal(ErrorInsightRule.RuleId, why.RuleId);
        Assert.Contains(why.WhatToCheck, c => c.Contains("orders-db.database.windows.net:1433 (Azure SQL)"));
    }
}

public sealed class DependencyGraphTests
{
    private static readonly Dependency Redis = new("cache-a.redis.cache.windows.net", 6380, "Azure Cache for Redis")
    {
        Provider = ProviderNames.Azure, ResourceType = "microsoft.cache/redis", ResourceName = "cache-a",
    };

    [Fact]
    public void Queries_by_type_and_name()
    {
        var kql = DependencyGraph.ResourcesQuery([Redis]);

        Assert.Contains("type in~ ('microsoft.cache/redis')", kql);
        Assert.Contains("name in~ ('cache-a')", kql);
    }

    [Fact]
    public void Matches_rows_to_dependencies_and_adds_health()
    {
        const string rows = """
            [{"id":"/subscriptions/s/resourceGroups/rg/providers/Microsoft.Cache/Redis/cache-a","name":"cache-a","type":"microsoft.cache/redis",
              "resourceGroup":"rg","location":"westeurope","provisioning":"Succeeded","publicAccess":"Disabled","privateEndpoints":1},
             {"id":"/x","name":"other","type":"microsoft.cache/redis"}]
            """;
        const string health = """[{"target":"/subscriptions/s/resourcegroups/rg/providers/microsoft.cache/redis/cache-a","state":"Degraded","summary":"Slow"}]""";

        var found = DependencyGraph.WithHealth(DependencyGraph.ParseResources(rows, [Redis]).ToList(), DependencyGraph.ParseHealth(health).ToList());

        var r = Assert.Single(found);
        Assert.Equal(("cache-a", "rg", "Disabled", 1, "Degraded", "Slow"), (r.Name, r.Container, r.PublicNetworkAccess, r.PrivateEndpoints, r.Health, r.HealthSummary));
    }
}
