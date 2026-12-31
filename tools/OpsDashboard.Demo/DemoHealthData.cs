namespace OpsDashboard.Demo;

public sealed class DemoQueues : IMessagingProvider
{
    public string Provider => "azure";
    public string SourceName => "Azure Service Bus";
    static MessageEntity E(string kind, string name, long active, long dead, long sched, double full, double ago) => new()
    { Provider = "azure", Namespace = "shop-bus", NamespaceId = Shop.Id("Microsoft.ServiceBus/namespaces", "shop-bus"), Kind = kind, Name = name, Active = active, DeadLetter = dead, Scheduled = sched,
      MaxSizeBytes = 1L << 30, SizeBytes = (long)(full * (1L << 30)), LastAccessed = Shop.Ago(ago), MaxDeliveryCount = 10, LockDuration = TimeSpan.FromSeconds(30), DeadLetterOnExpiration = true };
    public Task<ProviderResult<IReadOnlyList<MessageEntity>>> ListAsync(IReadOnlyList<CloudScope> s, CancellationToken c) => Shop.Ok(
        E("Queue", "payment-retries", 4210, 128, 0, .31, 1), E("Queue", "order-events", 12, 0, 0, .01, 1), E("Subscription", "orders/billing", 36, 7, 0, 0, 2),
        E("Subscription", "orders/warehouse", 4, 0, 0, 0, 1), E("Queue", "image-resize", 880, 0, 0, .86, 3), E("Queue", "email-outbox", 2, 0, 41, .01, 1));
}

public sealed class DemoExpiry : IExpiryProvider
{
    public string Provider => "azure";
    public string SourceName => "Azure Key Vault";
    static ExpiringItem I(string kind, string name, string where, double days) => new(kind, name, where, Shop.Now.AddDays(days)) { Provider = "azure" };
    public Task<ProviderResult<IReadOnlyList<ExpiringItem>>> ListAsync(IReadOnlyList<CloudScope> s, CancellationToken c) => Task.FromResult(new ProviderResult<IReadOnlyList<ExpiringItem>>([
        I("App registration secret", "deploy-pipeline", "shop-deploy", -1.5), I("Key Vault certificate", "shop-example-com", "shop-kv", 4.4), I("Key Vault secret", "courier-api-key", "shop-kv", 12.3),
        I("Key Vault secret", "mail-relay", "shop-kv", 26.2), I("Key Vault certificate", "internal-ca", "shop-kv", 211), I("Key Vault secret", "analytics-token", "shop-kv", 164)], [new BlindSpot("Azure Key Vault", "shop-kv-legacy in prod", "Your sign-in isn't allowed to list its secrets. It needs the Key Vault Reader role.")]));
}

public sealed class DemoJobs : IPipelineProvider
{
    public string Provider => "azure";
    public string SourceName => "Azure Data Factory";
    static IEnumerable<JobRun> Runs(string res, string name, int every, Func<int, string> status, string? msg = null) => Enumerable.Range(0, 60 / every).Select(i => new JobRun("Data Factory pipeline", res, name, status(i), Shop.Ago(60 * every * i + 25), "prod")
    { Provider = "azure", End = Shop.Ago(60 * every * i + 12), RunId = $"{name}{i}", Message = status(i) == "Failed" ? msg : null });
    public Task<ProviderResult<IReadOnlyList<JobRun>>> ListRunsAsync(IReadOnlyList<CloudScope> s, DateTimeOffset since, CancellationToken c) => Shop.Ok(
        [.. Runs("shop-adf", "nightly-sales-export", 12, i => i == 0 ? "Failed" : "Succeeded", "The sink rejected the file: access denied."), .. Runs("shop-adf", "stock-sync", 2, _ => "Succeeded"), .. Runs("shop-adf", "price-import", 6, _ => "Succeeded")]);
}
