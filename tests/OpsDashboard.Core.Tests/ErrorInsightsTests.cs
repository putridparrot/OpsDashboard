using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Tests;

public sealed class ErrorInsightsTests
{
    [Fact]
    public void Reads_the_exception_and_its_own_code_location_from_log_lines()
    {
        var d = ErrorInsights.DiagnoseLines([
            "info: Program[0]",
            "Unhandled exception. StackExchange.Redis.RedisConnectionException: It was not possible to connect to the redis server(s) cache.internal:6380. ConnectTimeout",
            "   at StackExchange.Redis.ConnectionMultiplexer.ExecuteAsyncImpl[T](Message message)",
            "   at Contoso.Distributed.RedisLockProvider.AcquireAsync(String lockKey, CancellationToken cancellationToken)",
            "   at Program.<Main>$(String[] args) in /src/Cleanup/Program.cs:line 43",
        ])!;

        Assert.Equal(("StackExchange.Redis.RedisConnectionException", "RedisConnectionException"), (d.ExceptionType, d.ShortType));
        Assert.Equal("Program.cs line 43, in Program.<Main>$", d.Location);
        Assert.Equal(FailureKind.Timeout, d.Kind);
        var dep = Assert.Single(d.Dependencies);
        Assert.Equal(("cache.internal", 6380, "External host"), (dep.Host, dep.Port, dep.Service));
    }

    [Fact]
    public void Without_source_files_the_first_frame_outside_the_framework_is_the_location()
    {
        var d = ErrorInsights.Diagnose("""
                  System.InvalidOperationException: The ConnectionString property has not been initialized.
                     at Microsoft.Data.SqlClient.SqlConnection.Open()
                     at Payments.Data.ChargeRepository.SaveAsync(Charge charge)
            """);

        Assert.Equal(("System.InvalidOperationException", "ChargeRepository.SaveAsync"), (d.ExceptionType, d.Location));
    }

    [Theory]
    [InlineData("Microsoft.Data.SqlClient.SqlException: Login failed for user '<token-identified principal>'.", FailureKind.Auth)]
    [InlineData("System.Net.Http.HttpRequestException: Name or service not known (payments.shop.svc.cluster.local:80)", FailureKind.Dns)]
    [InlineData("System.Net.Sockets.SocketException: Connection refused", FailureKind.Refused)]
    [InlineData("Microsoft.Data.SqlClient.SqlException: Could not find stored procedure 'sales.usp_Thing'.", FailureKind.NotFound)]
    [InlineData("System.ArgumentNullException: Value cannot be null. (Parameter 'connectionString')", FailureKind.Config)]
    [InlineData("Azure.RequestFailedException: Service request failed. Status: 429 (Too Many Requests)", FailureKind.Throttled)]
    [InlineData("0/3 nodes are available: 3 Insufficient memory.", FailureKind.Capacity)]
    public void Classifies_the_kind_of_failure(string text, FailureKind expected) =>
        Assert.Equal(expected, ErrorInsights.Diagnose(text).Kind);

    [Theory]
    [InlineData("Readiness probe failed: HTTP probe failed with statuscode: 503", "Probe answered 503")]
    [InlineData("Response status code does not indicate success: 503 (Service Unavailable).", "HTTP 503")]
    [InlineData("Microsoft.Data.SqlClient.SqlException (0x80131904): Login failed for user 'x'. Error Number:18456,State:1", "SQL 18456")]
    [InlineData("Microsoft.Data.SqlClient.SqlException: Database 'ordersdb' on server 'sql-x' is not currently available. Error Number:40613", "SQL 40613")]
    [InlineData("0/3 nodes are available: 3 Insufficient cpu. preemption: 0/3 nodes are available", "Insufficient cpu")]
    [InlineData("Failed to pull image \"registry.example.io/app:1.2\": rpc error: code = NotFound desc = failed to resolve reference: not found: manifest unknown", "Image tag not found")]
    [InlineData("503: Service Unavailable", "HTTP 503")]
    [InlineData("Error Number:207,State:1 Invalid column name 'Region'.", "SQL 207")]
    [InlineData("System.InvalidOperationException: Unable to resolve service for type 'Payments.IChargeClient' while attempting to activate 'Payments.Api'.", "Missing registration")]
    [InlineData("pods is forbidden: User \"me@x.com\" cannot list resource \"pods\" in API group \"\" in the namespace \"shop\"", "Kubernetes RBAC")]
    public void Recognises_known_errors_and_says_what_they_mean(string text, string code) =>
        Assert.Contains(ErrorInsights.Known(text), k => k.Code == code && k.Meaning.Length > 20);

    [Fact]
    public void An_in_cluster_address_is_a_kubernetes_service()
    {
        var dep = Assert.Single(ErrorInsights.Dependencies("HttpRequestException: Connection refused (gateway-svc.orders-dev.svc.cluster.local:80)"));

        Assert.Equal(("Kubernetes Service", new KubeServiceRef("gateway-svc", "orders-dev")), (dep.Service, dep.KubeService));
    }

    [Fact]
    public void Docs_hosts_and_path_segments_are_not_dependencies()
    {
        var deps = ErrorInsights.Dependencies("GET https://orders.example.com/x failed; see https://stackexchange.github.io/Timeouts; path /x.example.com/y");

        Assert.Equal(["orders.example.com"], deps.Select(d => d.Host));
    }

    [Fact]
    public void A_providers_knowledge_names_its_hosts_and_codes()
    {
        IReadOnlyList<IErrorKnowledge> knowledge = [new FakeKnowledge()];

        var d = ErrorInsights.Diagnose("Contoso.CloudException: FAKE123 calling db1.fakecloud.net:5432", knowledge);

        var dep = Assert.Single(d.Dependencies);
        Assert.Equal(("fake", "Fake DB", "db1"), (dep.Provider, dep.Service, dep.ResourceName));
        Assert.Contains(d.Known, k => k.Code == "FAKE123");
    }

    [Theory]
    [InlineData("System.Threading.Tasks.TaskCanceledException: A task was canceled.", FailureKind.Timeout)]
    [InlineData("DefaultAzureCredential failed to retrieve a token. Please run 'az login'.", FailureKind.Auth)]
    public void Classifies_cancellations_and_sign_in(string text, FailureKind kind) =>
        Assert.Equal(kind, ErrorInsights.Classify(text));

    [Fact]
    public void Nothing_recognised_means_no_findings()
    {
        Assert.Null(ErrorInsights.DiagnoseLines(["info: started", "info: done in 3s"]));
        Assert.False(ErrorInsights.Diagnose("Something odd happened").HasFindings);
    }

    [Fact]
    public void The_same_failure_has_the_same_signature()
    {
        var a = ErrorInsights.Diagnose("Unhandled exception. StackExchange.Redis.RedisConnectionException: timed out to cache-a.example.com:10000");
        var b = ErrorInsights.Diagnose("Unhandled exception. StackExchange.Redis.RedisConnectionException: other words, cache-a.example.com:10000 again");
        var c = ErrorInsights.Diagnose("Unhandled exception. StackExchange.Redis.RedisConnectionException: timed out to cache-b.example.com:10000");

        Assert.Equal(a.Signature, b.Signature);
        Assert.NotEqual(a.Signature, c.Signature);
    }

    [Fact]
    public void Advice_names_what_was_being_reached()
    {
        var dep = new Dependency("cache.example.com", 6380, "External host");

        Assert.Contains("cache.example.com", ErrorInsights.Advice(FailureKind.Timeout, dep));
        Assert.Contains("private endpoint", ErrorInsights.Advice(FailureKind.Timeout, dep));
    }

    private sealed class FakeKnowledge : IErrorKnowledge
    {
        public Dependency? Describe(string host, int? port) =>
            host.EndsWith(".fakecloud.net", StringComparison.Ordinal)
                ? new Dependency(host, port, "Fake DB") { Provider = "fake", ResourceName = host.Split('.')[0], ResourceType = "fake/db" }
                : null;

        public IEnumerable<KnownError> Known(string text) =>
            text.Contains("FAKE123") ? [new KnownError("FAKE123", "The fake cloud's error, explained at length.")] : [];
    }
}

public sealed class ErrorWordingTests
{
    [Fact]
    public void A_permission_gap_names_the_role_it_needs_and_the_firewall()
    {
        var d = ErrorWording.Diagnose("kv-prod: no permission to list secrets or certificates (needs Key Vault Reader, or list in an access policy), or its firewall blocks this network.");

        Assert.Equal(FailureKind.Auth, d.Kind);
        var role = Assert.Single(d.Known, k => k.Code == "Missing role");
        Assert.Contains("Key Vault Reader", role.Meaning);
        Assert.Contains(d.Known, k => k.Code == "Firewall");
        Assert.DoesNotContain(d.Known, k => k.Code == "No permission"); // the role-named rule covers it
    }

    [Fact]
    public void A_permission_gap_without_a_role_still_says_what_to_check() =>
        Assert.Equal(["No permission", "Firewall"], ErrorWording.Known("kv-dev: no permission to list secrets (or its firewall blocks this network)").Select(k => k.Code));

    [Fact]
    public void A_health_check_that_cannot_resolve_its_host_is_dns_and_points_at_the_vpn()
    {
        var d = ErrorWording.Diagnose(ErrorWording.HealthCheckText("https://orders-dev.internal/health", null, "host not found (private DNS? VPN?)"));

        Assert.Equal(FailureKind.Dns, d.Kind);
        Assert.Contains(d.Known, k => k.Code == "Host not found");
        Assert.Contains(d.Known, k => k.Code == "Not reachable from here");
        Assert.Equal("orders-dev.internal", Assert.Single(d.Dependencies).Host);
    }

    [Fact]
    public void A_failing_health_check_status_is_explained_once()
    {
        var d = ErrorWording.Diagnose(ErrorWording.HealthCheckText("https://orders.example.com/health", 503, """503: {"status":"Unhealthy"}"""));

        Assert.Single(d.Known, k => k.Code == "HTTP 503");
        Assert.Equal("orders.example.com", Assert.Single(d.Dependencies).Host);
    }

    [Fact]
    public void A_healthy_status_is_left_out_of_the_health_check_text() =>
        Assert.Equal("GET https://a.contoso.com/health\n{\"status\":\"Degraded\"}",
            ErrorWording.HealthCheckText("https://a.contoso.com/health", 200, "{\"status\":\"Degraded\"}"));

    [Theory]
    [InlineData("can't connect (ConnectionRefused)", "Connection refused", FailureKind.Refused)]
    [InlineData("can't connect (TimedOut)", "Connect timed out", FailureKind.Timeout)]
    [InlineData("can't connect (NetworkUnreachable)", "No route", FailureKind.Timeout)]
    [InlineData("timed out after 10 s", "No answer", FailureKind.Timeout)]
    [InlineData("Redirects (often to a sign-in page): point the check at an endpoint that answers directly.", "Redirect", FailureKind.Config)]
    [InlineData("A task was canceled.", "Cancelled", FailureKind.Timeout)]
    [InlineData("'}' is invalid after a property name. Expected a ':'. Path: $ | LineNumber: 2 | BytePositionInLine: 3.", "Invalid JSON", FailureKind.Config)]
    [InlineData("health checks: none of the 6 endpoints could be reached from this machine (timed out after 10 s). Connected to the VPN?", "Not reachable from here", FailureKind.Timeout)]
    public void Reads_the_apps_own_wording(string text, string code, FailureKind kind)
    {
        var d = ErrorWording.Diagnose(text);

        Assert.Contains(d.Known, k => k.Code == code && k.Meaning.Length > 20);
        Assert.Equal(kind, d.Kind);
    }

    [Theory]
    [InlineData("""{"status":"Degraded","checks":{"redis":"Unhealthy"}}""", "Degraded")]
    [InlineData("aks-dev in dev: 12 values stopped updating. It may be unreachable (VPN?), access may have changed, or it was removed.", "Gone quiet")]
    [InlineData("Teams returned 404.", "Teams 404")]
    [InlineData("No Teams webhook is set in Settings → Notifications.", "No webhook")]
    [InlineData("Could not load file or assembly 'Azure.Core, Version=1.40.0.0, Culture=neutral, PublicKeyToken=92742159e12e44c8'.", "Missing assembly")]
    public void Recognises(string text, string code) =>
        Assert.Contains(ErrorWording.Known(text), k => k.Code == code && k.Meaning.Length > 20);

    [Fact]
    public void Kubernetes_rbac_names_who_cannot_do_what_where()
    {
        var known = Assert.Single(ErrorWording.Known("""pods is forbidden: User "alice" cannot list resource "pods" in API group "" in the namespace "orders-dev" """));

        Assert.Equal("Kubernetes RBAC", known.Code);
        Assert.Contains("alice can't list pods in orders-dev", known.Meaning);
    }

    [Fact]
    public void Json_positions_are_shown_counting_from_one() =>
        Assert.Contains("line 1, character 1", Assert.Single(ErrorWording.Known("Path: $ | LineNumber: 0 | BytePositionInLine: 0.")).Meaning);

    [Fact]
    public void Text_nothing_recognises_is_left_as_the_shared_rules_found_it()
    {
        Assert.Empty(ErrorWording.Known("All good"));
        Assert.Empty(ErrorWording.Known(null));
        Assert.False(ErrorWording.Diagnose("Something odd happened").HasFindings);
    }

    [Fact]
    public void Findings_get_a_cause_only_when_they_are_a_problem_and_say_something_recognisable()
    {
        Assert.Null(ErrorWording.ForFinding(Severity.Info, "Connection refused (orders.contoso.com:443)"));
        Assert.Null(ErrorWording.ForFinding(Severity.Warning, "Something odd happened"));
        Assert.Null(ErrorWording.ForFinding(Severity.Warning, "See https://orders.example.com for more")); // a host alone isn't an error
        Assert.Null(ErrorWording.ForFinding(Severity.Error, null));

        Assert.NotNull(ErrorWording.ForFinding(Severity.Warning, "Connection refused (orders.contoso.com:443)"));
        Assert.NotNull(ErrorWording.ForFinding(Severity.Error, "https://orders.example.com/health")); // the host in the URL is looked up
        Assert.NotNull(ErrorWording.ForFinding(Severity.Critical, "https://orders.internal/health\ncan't connect (TimedOut)\nFailing 3 checks in a row."));
    }
}

public sealed class ErrorInsightRuleTests
{
    private static readonly ExplanationEngine Engine = new([.. CommonRules.All, new ErrorInsightRule([])]);

    [Fact]
    public void Errors_no_other_rule_knows_are_explained_from_their_text()
    {
        var why = Engine.Explain(new InvalidOperationException("Microsoft.Data.SqlClient.SqlException: Invalid object name 'dbo.Orders'."), "Loading orders");

        Assert.Equal(ErrorInsightRule.RuleId, why.RuleId);
        Assert.Equal("SQL 208", why.Summary);
        Assert.NotNull(why.Diagnosis);
        Assert.Contains(why.WhatToCheck, c => c.StartsWith("The message was:", StringComparison.Ordinal));
    }

    [Fact]
    public void The_common_rules_still_come_first() =>
        Assert.Equal("core.forbidden", Engine.Explain(new SdkStyleException(403, "Forbidden", "Status: 403 (Forbidden)"), "Listing").RuleId);

    [Fact]
    public void Text_that_says_nothing_recognisable_stays_unrecognised() =>
        Assert.Equal("core.unrecognised", Engine.Explain(new InvalidOperationException("Something odd"), "Listing").RuleId);
}
