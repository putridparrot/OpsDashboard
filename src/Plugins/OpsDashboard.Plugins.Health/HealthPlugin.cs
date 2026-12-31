using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Messaging;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Plugins.Health;

/// <summary>
/// Things that fail quietly: secrets and certificates that expire, message queues that back up or dead-letter, and background
/// jobs that fail or stop. Cloud-neutral: it reads whatever the cloud plugins provide.
/// </summary>
public sealed class HealthPlugin : IOpsPlugin
{
    public const string PluginId = "health";

    public string Id => PluginId;

    public string Name => "Quiet failures";

    public string Description =>
        "Expiring secrets, certificates and credentials (dates only, never values), message queue backlogs and dead letters (counts only, " +
        "never messages) and background job runs. Read-only.";

    public string Group => PluginGroups.Platform;

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new("Expiring soon", "expiry", "CalendarError", 49) { Group = PluginGroups.Planning },
        new("Message queues", "messaging", "MailInbox", 50),
        new("Background jobs", "jobs", "ArrowRepeatAll", 51),
    ];

    public IReadOnlyList<PluginPart> Parts { get; } =
    [
        new("expiry", "Expiring soon", "Secrets, certificates and credentials about to expire")
        {
            Registers = [typeof(ExpiryCheck), typeof(ExpiryDigest)], Pages = ["expiry"],
        },
        new("messaging", "Message queues", "Backlogs and dead letters, from every cloud")
        {
            Registers = [typeof(MessagingCheck), typeof(MessagingSignals)], Pages = ["messaging"],
        },
        new("jobs", "Background jobs", "Pipeline and workflow runs that failed or stopped, from every cloud")
        {
            Registers = [typeof(BackgroundJobCheck), typeof(JobsDigest)], Pages = ["jobs"],
        },
    ];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<ExpiryService>();
        services.AddSingleton<MessagingService>();
        services.AddSingleton<PipelineService>();
        services.AddSingleton<IMonitorTask, ExpiryCheck>();
        services.AddSingleton<IMonitorTask, MessagingCheck>();
        services.AddSingleton<IMonitorTask, BackgroundJobCheck>();
        services.AddSingleton<Core.Signals.ISignalSource, MessagingSignals>();
        services.AddSingleton<IDigestContributor, ExpiryDigest>();
        services.AddSingleton<IDigestContributor, JobsDigest>();
        services.AddSingleton<IDigestContributor, AlertsDigest>();
    }
}

/// <summary>Kept with the app's settings, so it's exported and imported with them.</summary>
public sealed class HealthSettings
{
    /// <summary>Days before expiry that it's a warning.</summary>
    public int WarnDays { get; set; } = 30;

    /// <summary>Days before expiry that it's an error.</summary>
    public int ErrorDays { get; set; } = 7;

    /// <summary>Also read things that belong to your account rather than an environment (app registrations you own).</summary>
    public bool IncludeAccountWide { get; set; } = true;

    /// <summary>Extra hosts whose TLS certificate is checked, besides those of the https health checks.</summary>
    public List<string> TlsHosts { get; set; } = [];

    public long DeadLetterThreshold { get; set; }

    public long BacklogThreshold { get; set; } = 1000;

    public int GrowingChecks { get; set; } = 3;

    /// <summary>How far back job runs are read.</summary>
    public int JobLookbackHours { get; set; } = 72;

    public MessagingThresholds Thresholds() => new()
    {
        DeadLetterThreshold = DeadLetterThreshold,
        BacklogThreshold = BacklogThreshold,
        GrowingChecks = Math.Max(GrowingChecks, 2),
    };
}
