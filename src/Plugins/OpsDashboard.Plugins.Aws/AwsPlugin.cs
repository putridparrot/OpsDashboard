using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Aws;

/// <summary>AWS. So far only what it publishes about itself, which needs no sign-in; accounts and resources come later.</summary>
public sealed class AwsPlugin : IOpsPlugin
{
    public const string StatusCard = "aws.status";

    public string Id => ProviderNames.Aws;

    public string Name => "AWS";

    public string Description => "AWS's public status: open and recent events by region and service. Also explains AWS error codes and host names. Needs no account or sign-in.";

    public string Group => PluginGroups.Clouds;

    public IReadOnlyList<NavItem> NavItems => [new("AWS status", "aws/status", "HeartPulse", 41) { Group = Name }];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<AwsStatus>();
        services.AddSingleton<IErrorKnowledge, AwsErrorKnowledge>();
        services.AddSingleton<IServiceHealthProvider>(sp => sp.GetRequiredService<AwsStatus>());
        services.AddSingleton<IOverviewCards, AwsCards>();
    }
}

public sealed class AwsCards : IOverviewCards
{
    public IReadOnlyList<CardKind> Kinds { get; } =
    [
        new(AwsPlugin.StatusCard, "AWS status", "Open events on AWS's public status page that affect what you follow.", typeof(AwsStatusCard))
        {
            Href = _ => "aws/status", CheckId = "core.provider-health",
        },
    ];
}
