namespace OpsDashboard.Demo;

/// <summary>The services map: payments-api is failing, which degrades orders-api.</summary>
public sealed class DemoServiceMap : IServiceMapProvider
{
    public string Provider => "azure";
    public string SourceName => "Application Insights";
    static TrafficStats S(long n, long f, double p) => new(n, f, p);
    static ServiceNode N(string n, ServiceKind k, TrafficStats now, TrafficStats was, string? host = null) => new(n, n, k, "azure", now, was) { Host = host, Instances = 3, EnvironmentName = "prod", Origins = ["shop-ai"] };
    static ServiceEdge E(string a, string b, string t, TrafficStats now, TrafficStats was, params string[] codes) => new(a, b, t, "azure", now, was) { FailureCodes = codes, Origins = ["shop-ai"] };
    public Task<ProviderResult<ServiceMap>> GetMapAsync(IReadOnlyList<CloudScope> s, TimeSpan w, CancellationToken c) => Task.FromResult(new ProviderResult<ServiceMap>(new ServiceMap(
    [
        N("storefront", ServiceKind.Service, S(12400, 31, 210), S(12100, 28, 205), "Kubernetes"), N("catalog-api", ServiceKind.Service, S(39000, 4, 48), S(38200, 6, 47), "Kubernetes"),
        N("orders-api", ServiceKind.Service, S(6200, 255, 620), S(6100, 7, 180), "Kubernetes"), N("payments-api", ServiceKind.Service, S(2100, 252, 940), S(2050, 2, 140), "Kubernetes"),
        N("search-api", ServiceKind.Service, S(8800, 9, 90), S(8700, 8, 88), "App Service"), N("invoice-worker", ServiceKind.Service, S(540, 0, 310), S(560, 0, 300), "Function App"),
        N("shop-redis", ServiceKind.Cache, S(112000, 0, 2), S(110000, 0, 2)), N("payments-db", ServiceKind.Database, S(2600, 250, 35), S(2500, 0, 12)), N("orders-db", ServiceKind.Database, S(18000, 0, 9), S(17800, 0, 9)),
        N("order-events", ServiceKind.Messaging, S(5900, 0, 14), S(5800, 0, 14)), N("api.courier.example", ServiceKind.External, S(1200, 6, 410), S(1180, 5, 400)),
    ],
    [
        E("storefront", "catalog-api", "HTTP", S(39000, 4, 48), S(38200, 6, 47)), E("storefront", "orders-api", "HTTP", S(6200, 255, 620), S(6100, 7, 180), "500"), E("storefront", "search-api", "HTTP", S(8800, 9, 90), S(8700, 8, 88)),
        E("catalog-api", "shop-redis", "Redis", S(112000, 0, 2), S(110000, 0, 2)), E("orders-api", "payments-api", "HTTP", S(2100, 252, 940), S(2050, 2, 140), "500"), E("orders-api", "orders-db", "SQL", S(18000, 0, 9), S(17800, 0, 9)),
        E("orders-api", "order-events", "Service Bus", S(5900, 0, 14), S(5800, 0, 14)), E("payments-api", "payments-db", "SQL", S(2600, 250, 35), S(2500, 0, 12), "18456"),
        E("order-events", "invoice-worker", "Service Bus", S(540, 0, 310), S(560, 0, 300)), E("invoice-worker", "api.courier.example", "HTTP", S(1200, 6, 410), S(1180, 5, 400)),
    ], w) { Sources = [new("azure", "shop-ai", "shop-ai", 69000, 204000) { EnvironmentName = "prod" }] }, []));
    public Task<ServiceDetails> GetDetailsAsync(ServiceNode n, TimeSpan w, CancellationToken c) => Task.FromResult(new ServiceDetails(
        [new("POST /payments", S(1700, 250, 980)) { FailureCodes = ["500"] }, new("GET /payments/{id}", S(400, 2, 60))], [new("SqlException", "Login failed for user 'payments-api'.", 250, null)], []));
}

/// <summary>Issues, versions and release measurements. Investigations and slowdowns are empty.</summary>
public sealed class DemoTelemetry : ITelemetryProvider
{
    public string Provider => "azure";
    public string SourceName => "Application Insights";
    static IssueSummary I(string id, string type, string method, string msg, string svc, string[] versions, long total, long d, long p, long users, double firstMin, double lastMin, Func<int, long> trend) => new()
    { ProblemId = id, Type = type, Method = method, Message = msg, Services = [svc], Versions = versions, Total = total, Last24h = d, Previous24h = p, Users = users, Operations = d, FirstSeen = Shop.Ago(firstMin), LastSeen = Shop.Ago(lastMin), Trend = [.. Enumerable.Range(0, 28).Select(trend)] };
    public Task<ProviderResult<IReadOnlyList<IssueSummary>>> GetIssuesAsync(IReadOnlyList<CloudScope> s, CancellationToken c) => Shop.Ok(
        I("SqlException at PaymentStore.OpenAsync", "Microsoft.Data.SqlClient.SqlException", "PaymentStore.OpenAsync", "Login failed for user 'payments-api'.", "payments-api", ["2.4.1"], 250, 250, 0, 214, 42, 1, i => i == 27 ? 250 : 0),
        I("HttpRequestException at PaymentsClient.ChargeAsync", "System.Net.Http.HttpRequestException", "PaymentsClient.ChargeAsync", "Response status code does not indicate success: 500.", "orders-api", ["3.1.0"], 268, 255, 5, 209, 9000, 1, i => i == 27 ? 255 : i % 9 == 0 ? 2 : 0),
        I("TimeoutException at CourierClient.QuoteAsync", "System.TimeoutException", "CourierClient.QuoteAsync", "The operation has timed out.", "invoice-worker", ["1.8.2"], 610, 96, 52, 0, 15000, 20, i => 6 + i * i / 24),
        I("NullReferenceException at BasketView.Render", "System.NullReferenceException", "BasketView.Render", "Object reference not set to an instance of an object.", "storefront", ["5.0.3", "5.0.4"], 143, 11, 12, 9, 18000, 90, i => 4 + i % 4));
    public Task<ProviderResult<IReadOnlyList<OperationMatch>>> FindOperationsAsync(IReadOnlyList<CloudScope> s, OperationSearch q, CancellationToken c) => Shop.Ok<OperationMatch>();
    public Task<ProviderResult<IReadOnlyList<CallRecord>>> GetCallsAsync(IReadOnlyList<CloudScope> s, string o, DateTimeOffset? a, CancellationToken c) => Shop.Ok<CallRecord>();
    public Task<ProviderResult<IReadOnlyList<CallBaseline>>> GetBaselinesAsync(IReadOnlyList<CloudScope> s, IReadOnlyList<CallRecord> r, CancellationToken c) => Shop.Ok<CallBaseline>();
    public Task<ProviderResult<BlastRadius?>> GetBlastRadiusAsync(IReadOnlyList<CloudScope> s, CallRecord r, CancellationToken c) => Task.FromResult(new ProviderResult<BlastRadius?>(null, []));
    public Task<ProviderResult<IReadOnlyList<PerfRow>>> GetPerformanceAsync(IReadOnlyList<CloudScope> s, long m, CancellationToken c) => Shop.Ok<PerfRow>();
    public Task<ProviderResult<IReadOnlyList<SlowCall>>> GetSlowestAsync(IReadOnlyList<CloudScope> s, PerfGroup g, CancellationToken c) => Shop.Ok<SlowCall>();
    public Task<ProviderResult<IReadOnlyDictionary<string, SloWindows>>> GetSloWindowsAsync(IReadOnlyList<CloudScope> s, IReadOnlyList<SloRequest> r, CancellationToken c) => Task.FromResult(new ProviderResult<IReadOnlyDictionary<string, SloWindows>>(new Dictionary<string, SloWindows>(), []));
    public Task<ProviderResult<TelemetryInventory>> GetRecentServicesAsync(IReadOnlyList<CloudScope> s, TimeSpan w, CancellationToken c) => Task.FromResult(new ProviderResult<TelemetryInventory>(new([], []), []));
    public Task<ProviderResult<IReadOnlyList<VersionObservation>>> GetVersionsAsync(IReadOnlyList<CloudScope> s, TimeSpan l, CancellationToken c) => Shop.Ok(
        new VersionObservation("payments-api", "2.4.0", Shop.Ago(9000), Shop.Ago(47), 90000, 0), new VersionObservation("payments-api", "2.4.1", Shop.Ago(48), Shop.Ago(1), 2100, 2100),
        new VersionObservation("orders-api", "3.1.0", Shop.Ago(15000), Shop.Ago(1), 240000, 6200), new VersionObservation("catalog-api", "7.12.0", Shop.Ago(15000), Shop.Ago(1), 900000, 39000), new VersionObservation("storefront", "5.0.3", Shop.Ago(15000), Shop.Ago(1441), 300000, 0), new VersionObservation("storefront", "5.0.4", Shop.Ago(1440), Shop.Ago(1), 290000, 12400));
    public Task<ProviderResult<ReleaseMeasurement>> GetReleaseMeasurementAsync(IReadOnlyList<CloudScope> s, ReleaseWindow w, CancellationToken c) => Task.FromResult(new ProviderResult<ReleaseMeasurement>(w.Service == "payments-api"
        ? new([new(false, 2050, 2, 140), new(true, 2100, 252, 940)], [new("SqlException at PaymentStore.OpenAsync", 0, 0, 250, "Login failed for user 'payments-api'.", "op1", "Microsoft.Data.SqlClient.SqlException", "", "")], [new("payments-db", false, 2500, 0, "SQL", []), new("payments-db", true, 2600, 250, "SQL", ["18456"])])
        : new([new(false, 12100, 28, 205), new(true, 12400, 31, 204)], [], []), []));
}
