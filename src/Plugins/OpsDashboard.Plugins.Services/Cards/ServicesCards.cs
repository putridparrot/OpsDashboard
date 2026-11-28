using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Plugins.Services.Cards;

/// <summary>Overview cards: services that need a look, and one service.</summary>
public sealed class ServicesCards : IOverviewCards
{
    public const string Health = "services.health";
    public const string Service = "services.service";
    private const string CheckId = "core.services";

    public IReadOnlyList<CardKind> Kinds { get; } =
    [
        new(Health, "Services that need a look", "Services that are failing, degraded or have gone silent.", typeof(ServicesHealthCard))
        {
            Href = _ => "services", CheckId = CheckId,
        },
        new(Service, "One service", "A service's health, traffic and failing calls.", typeof(ServiceCard))
        {
            Href = key => $"services?select={Uri.EscapeDataString(key ?? "")}", CheckId = CheckId, NeedsKey = true,
        },
    ];
}
