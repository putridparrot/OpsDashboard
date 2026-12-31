namespace OpsDashboard.Demo;

/// <summary>What the app would have recorded over the last few days.</summary>
public static class DemoHistory
{
    /// <summary>Fills in signals, yesterday's snapshot and queue counts, before the checks start.</summary>
    public static void Run(IServiceProvider services)
    {
        var environment = services.GetRequiredService<SettingsService>().Current.Environments[0];

        var signals = services.GetRequiredService<SignalStore>();
        for (var half = 72 * 2; half > 0; half--)
            signals.Append([.. DemoMetrics.All.Select(m => (
                new SignalSeries { Metric = m.M, Subject = m.S, EnvironmentName = environment.Name, Source = "Azure Monitor metrics", Provider = "azure", Limit = 100 },
                Math.Round(m.V(half / 2.0), 1)))], Shop.Ago(half * 30));

        var old = new Snapshot
        {
            EnvironmentId = environment.Id, EnvironmentName = environment.Name, TakenAt = Shop.Now.AddHours(-26),
            Scopes = [.. environment.Scopes.Select(s => $"{s.Provider}:{s.Id}")],
            Resources = [.. DemoInventory.All(old: true).Select(SnapshotResource.From)],
            Costs = DemoCost.Lines(),
        };
        services.GetRequiredService<SnapshotStore>().Add(old, new SnapshotSummary
        {
            Id = old.Id, EnvironmentId = environment.Id, EnvironmentName = environment.Name, TakenAt = old.TakenAt, Resources = old.Resources.Count,
        });

        // Three earlier counts that climb to today's, so the queue counts as growing.
        var queue = $"{Shop.Id("Microsoft.ServiceBus/namespaces", "shop-bus")}|payment-retries".ToLowerInvariant();
        services.GetRequiredService<DocumentStore>().Set("messaging-history", queue,
            Enumerable.Range(1, 3).Reverse().Select(i => new MessageSample(Shop.Ago(15 * i), 4210 - i * 1100, 128 - i * 40)).ToList());
    }

    /// <summary>Every finding turns up in the first seconds, so once all checks have run, give each a time that fits the story.</summary>
    public static async Task AgeFindingsAsync(IServiceProvider services)
    {
        var scheduler = services.GetRequiredService<Core.Monitoring.MonitorScheduler>();
        while (scheduler.LatestRuns().Count < scheduler.Tasks.Count)
            await Task.Delay(100);

        string[] incident = ["payments-api", "payments-db", "orders-api", "HttpRequest", "payment-retries"];
        var findings = services.GetRequiredService<FindingService>();
        services.GetRequiredService<FindingStore>().Save(findings.All().Select((finding, i) =>
        {
            var minutes = finding.Title.Contains("SqlException") ? 42 : incident.Any(finding.Title.Contains) ? 40 - 3 * (i % 8) : 2000 + 97 * i;
            return finding with { FirstSeen = Shop.Ago(minutes), StatusChangedAt = Shop.Ago(minutes), Occurrences = Math.Max(1, minutes / 5) };
        }).ToList());
        findings.Touch();
        Console.WriteLine("Demo ready");
    }
}
