namespace OpsDashboard.Demo;

/// <summary>Times and ids shared by all the made-up data.</summary>
public static class Shop
{
    public static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    public static DateTimeOffset Ago(double min) => Now.AddMinutes(-min);
    public static string Id(string type, string name) => $"/subscriptions/shop-prod/resourceGroups/shop-rg/providers/{type}/{name}";
    public static Task<ProviderResult<IReadOnlyList<X>>> Ok<X>(params X[] x) => Task.FromResult(new ProviderResult<IReadOnlyList<X>>(x, []));
}

public sealed class DemoSignIn : ISignInProvider
{
    public string Provider => "azure";
    public string DisplayName => "Azure";
    public Task<SignInStatus> GetStatusAsync(CancellationToken c) => Task.FromResult(new SignInStatus(true, "Azure CLI", "sam@example.com"));
}

public sealed class DemoScopes : IScopeDiscovery
{
    public string Provider => "azure";
    public string TopScopesName => "subscriptions";
    public string? ChildScopesName => "groups, clusters and telemetry";
    public Task<IReadOnlyList<CloudScope>> ListScopesAsync(CloudScope? parent, CancellationToken c) => Task.FromResult<IReadOnlyList<CloudScope>>(parent is null ? [new("azure", ScopeKinds.Subscription, "shop-prod", "Shop production")] : []);
    public CloudScope? GetParent(CloudScope scope) => null;
    public string ShowScopeCommand(CloudScope scope) => $"az account show -s {scope.Id}";
}

public sealed class DemoInventory : IResourceInventoryProvider
{
    public string Provider => "azure";
    public string SourceName => "Azure Resource Graph";
    public static CloudResource[] All(bool old) => [.. new (string, string, string)[] { ("Microsoft.Web/serverfarms", "shop-plan", old ? "P1v3 × 3" : "P1v3 × 4"), ("Microsoft.Web/sites", "search-api", ""), ("Microsoft.Sql/servers/databases", "shop-sql/payments-db", "S3"), ("Microsoft.Sql/servers/databases", "shop-sql/orders-db", old ? "S3" : "S4"), ("Microsoft.Cache/Redis", "shop-redis", "Standard C1"), ("Microsoft.ServiceBus/namespaces", "shop-bus", "Standard"), ("Microsoft.KeyVault/vaults", "shop-kv", "standard"), old ? ("Microsoft.Storage/storageAccounts", "shopoldexports", "Standard_LRS") : ("Microsoft.Storage/storageAccounts", "shopexports", "Standard_ZRS") }
        .Select(r => new CloudResource("azure", Shop.Id(r.Item1, r.Item2.Split('/')[^1]), r.Item2, r.Item1, "uksouth", "shop-prod", "shop-rg", new Dictionary<string, string>(), "Azure Resource Graph") { Sku = r.Item3 })];
    public Task<ProviderResult<IReadOnlyList<CloudResource>>> ListResourcesAsync(IReadOnlyList<CloudScope> s, ResourceQuery q, CancellationToken c) => Shop.Ok(All(false));
    public string DescribeCommand(IReadOnlyList<CloudScope> s, ResourceQuery q) => "az resource list -g shop-rg";
}

public sealed class DemoCost : ICostProvider
{
    public string Provider => "azure";
    public string SourceName => "Azure Cost Management";
    public static CostLine[] Lines()
    {
        var today = DateOnly.FromDateTime(Shop.Now.UtcDateTime); var l = new List<CostLine>();
        for (var d = 34; d >= 1; d--)
        {
            var wave = (decimal)(1 + .05 * Math.Sin(d)); var at = today.AddDays(-d);
            l.Add(new("shop-prod", "shop-rg", "Azure Kubernetes Service", at, Math.Round(41 * wave, 2), "GBP")); l.Add(new("shop-prod", "shop-rg", "SQL Database", at, Math.Round((d <= 2 ? 58 : 19) * wave, 2), "GBP"));
            l.Add(new("shop-prod", "shop-rg", "App Service", at, Math.Round((d <= 1 ? 22 : 16.5m) * wave, 2), "GBP")); l.Add(new("shop-prod", "shop-data", "Storage", at, Math.Round(6 * wave, 2), "GBP")); l.Add(new("shop-prod", "shop-data", "Azure Cache for Redis", at, 4.2m, "GBP"));
        }
        return [.. l];
    }
    public Task<ProviderResult<IReadOnlyList<CostLine>>> GetDailyAsync(IReadOnlyList<CloudScope> s, DateOnly from, DateOnly to, CancellationToken c) => Shop.Ok(Lines().Where(x => x.Date >= from && x.Date <= to).ToArray());
}

public sealed class DemoChanges : IChangeFeed
{
    public string Name => "Azure configuration changes";
    static ChangeEvent C(double min, ChangeKind k, string t, string d, string? who = null) => new(Shop.Ago(min), k, t, k == ChangeKind.Deployment ? "Kubernetes rollouts" : "Azure configuration changes") { Detail = d, Actor = who, EnvironmentName = "prod" };
    public Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition e, DateTimeOffset from, DateTimeOffset to, CancellationToken c) => Shop.Ok(new[] {
        C(49, ChangeKind.Deployment, "payments-api rolled out", "shop/payments:2.4.0 → shop/payments:2.4.1"), C(71, ChangeKind.Configuration, "Secret payments-db-user updated in shop-kv", "A new version was added. Values are never read.", "sam@example.com"),
        C(205, ChangeKind.Change, "shop-plan updated", "Capacity 3 → 4", "alex@example.com"), C(1440, ChangeKind.Deployment, "storefront rolled out", "shop/storefront:5.0.3 → shop/storefront:5.0.4") }.Where(x => x.At >= from && x.At <= to).ToArray());
}

public sealed class DemoHealth : IServiceHealthProvider
{
    public string Provider => "azure";
    public string SourceName => "Azure Service Health";
    public Task<ProviderResult<IReadOnlyList<HealthEvent>>> ListEventsAsync(IReadOnlyList<CloudScope> s, TimeSpan h, CancellationToken c) => Shop.Ok(
        new HealthEvent("azure", "maint1", HealthEventKind.PlannedMaintenance, "Planned maintenance: Azure SQL Database in UK South", true, SourceName) { Summary = "Databases may briefly disconnect while they move to updated hosts. Retry logic handles it.", Start = Shop.Now.AddDays(5), End = Shop.Now.AddDays(5.25), LastUpdated = Shop.Ago(700), Services = ["SQL Database"], Regions = ["UK South"], TrackingId = "DEMO-101" },
        new HealthEvent("azure", "adv1", HealthEventKind.HealthAdvisory, "An older Kubernetes version leaves support soon", true, SourceName) { Summary = "Clusters on that version keep running, but get no more fixes. Plan an upgrade.", Start = Shop.Ago(9000), LastUpdated = Shop.Ago(4000), Services = ["Azure Kubernetes Service"], Regions = ["Global"], TrackingId = "DEMO-102" },
        new HealthEvent("azure", "old1", HealthEventKind.ServiceIssue, "Slow queries in Log Analytics", false, SourceName) { Summary = "Queries took longer than usual after a configuration change, since rolled back.", Start = Shop.Ago(12000), End = Shop.Ago(11800), LastUpdated = Shop.Ago(11000), Services = ["Log Analytics"], Regions = ["UK South"], TrackingId = "DEMO-100" });
    public Task<ProviderResult<IReadOnlyList<ResourceHealthStatus>>> ListUnhealthyResourcesAsync(IReadOnlyList<CloudScope> s, CancellationToken c) => Shop.Ok<ResourceHealthStatus>();
    public IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> s) => [];
}

public sealed class DemoMetrics : ISignalSource
{
    public string Name => "Azure Monitor metrics";
    public IReadOnlyList<SignalMetric> Metrics => [new("metric.sql.storage", "Azure SQL database storage used", "%"), new("metric.redis.memory", "Redis memory used", "%"), new("metric.plan.cpu", "App Service plan CPU", "%")];
    public static readonly (string M, string S, Func<double, double> V)[] All = [
        ("metric.sql.storage", "shop-sql/orders-db", h => 88.4 - h * .055 + Math.Sin(h) * .15), ("metric.sql.storage", "shop-sql/payments-db", h => 41 + h * .002),
        ("metric.redis.memory", "shop-redis", h => 63 + 9 * Math.Sin((h + 15) / 24 * 2 * Math.PI)), ("metric.plan.cpu", "shop-plan", h => 38 + 24 * Math.Sin((h + 14) / 24 * 2 * Math.PI) + 3 * Math.Sin(h * 2.3))];
    public Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> e, CancellationToken c) =>
        Shop.Ok(All.Select(a => new SignalSample(a.M, a.S, Math.Round(a.V(0), 1)) { EnvironmentName = "prod", Provider = "azure", Limit = 100 }).ToArray());
}
