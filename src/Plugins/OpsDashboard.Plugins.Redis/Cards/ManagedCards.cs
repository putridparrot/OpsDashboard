using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Plugins.Redis.Cards;

/// <summary>Overview cards: Redis caches and SignalR services with problems.</summary>
public sealed class ManagedCards : IOverviewCards
{
    public const string Caches = "managed.redis";
    public const string Realtime = "managed.signalr";
    private const string CheckId = "core.caches-realtime";

    public IReadOnlyList<CardKind> Kinds { get; } =
    [
        new(Caches, "Redis caches", "Caches with problems: memory, load, settings.", typeof(RedisCachesCard)) { Href = _ => "redis", CheckId = CheckId },
        new(Realtime, "SignalR services", "SignalR services with problems: connections, errors, settings.", typeof(SignalRServicesCard)) { Href = _ => "signalr", CheckId = CheckId },
    ];
}
