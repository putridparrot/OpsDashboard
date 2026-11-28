using OpsDashboard.Core.Model;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Core.Plugins;

/// <summary>
/// Something attached to the Overview: a card rendered by <see cref="Component"/> (a Blazor component type from the
/// contributing plugin) with <see cref="Parameters"/>. <see cref="Severity"/>, when set, colours the card's border.
/// </summary>
public sealed record OverviewItem(string Key, string Title, Type Component, IReadOnlyDictionary<string, object?> Parameters)
{
    public int Order { get; init; } = 100;
    public Severity? Severity { get; init; }
}

/// <summary>Lets a plugin attach cards to the Overview. Register implementations as singletons.</summary>
public interface IOverviewContributor
{
    IReadOnlyList<OverviewItem> Items();

    /// <summary>Raised when the items (or their state) change, so the Overview re-renders.</summary>
    event Action? Changed;
}

/// <summary>
/// A kind of card that can be pinned to the Overview from its page, e.g. "Kubernetes problems" or "One service".
/// <see cref="Component"/> renders the card's body and takes a <c>Key</c> parameter (which cluster, which service…;
/// null for cards about everything). Cards show what the background checks and recent reads already hold, so the
/// Overview opens at once and adds no load.
/// </summary>
/// <param name="Type">Stable id, saved with each pin.</param>
public sealed record CardKind(string Type, string Name, string Description, Type Component)
{
    /// <summary>The page the card links to, given its key.</summary>
    public Func<string?, string> Href { get; init; } = _ => "";

    /// <summary>
    /// The background check its data comes from. If that check fails, or can't see part of what it covers, the card
    /// says so, so a card never looks fine just because nothing could be read.
    /// </summary>
    public string? CheckId { get; init; }

    /// <summary>Cards about one thing (a cluster, a service) are pinned from that thing's page, not added from the Overview.</summary>
    public bool NeedsKey { get; init; }
}

/// <summary>Lets a plugin offer kinds of Overview card. Register implementations as singletons.</summary>
public interface IOverviewCards
{
    IReadOnlyList<CardKind> Kinds { get; }
}

/// <summary>One card on the Overview: its kind, what it's about, and its title.</summary>
public sealed record PinnedCard(string Type, string? Key, string Title)
{
    public bool SameAs(string type, string? key) =>
        string.Equals(Type, type, StringComparison.Ordinal) && string.Equals(Key ?? "", key ?? "", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Pinning, unpinning and ordering the Overview's cards. Pure apart from saving, so it's unit tested.</summary>
public static class Board
{
    /// <summary>What a new install's Overview shows until it's changed.</summary>
    public static IReadOnlyList<PinnedCard> Defaults { get; } =
    [
        new(CoreCardTypes.OpenFindings, null, "Open findings"),
        new(CoreCardTypes.AlertsFiring, null, "Alerts still firing"),
        new(CoreCardTypes.BlindSpots, null, "Blind spots"),
        new(CoreCardTypes.ProviderIssues, null, "Provider issues and maintenance"),
    ];

    public static IReadOnlyList<PinnedCard> Cards(AppSettings settings) => settings.OverviewCards ?? Defaults;

    public static bool IsPinned(AppSettings settings, string type, string? key) => Cards(settings).Any(c => c.SameAs(type, key));

    /// <summary>Pins it (at the end), or unpins it if it's already there.</summary>
    public static void Toggle(AppSettings settings, string type, string? key, string title)
    {
        var cards = Cards(settings).ToList();
        if (cards.RemoveAll(c => c.SameAs(type, key)) == 0)
            cards.Add(new PinnedCard(type, key, title));
        settings.OverviewCards = cards;
    }

    public static void Remove(AppSettings settings, PinnedCard card) =>
        settings.OverviewCards = Cards(settings).Where(c => !c.SameAs(card.Type, card.Key)).ToList();

    /// <summary>Moves a card earlier (-1) or later (+1).</summary>
    public static void Move(AppSettings settings, PinnedCard card, int by)
    {
        var cards = Cards(settings).ToList();
        var at = cards.FindIndex(c => c.SameAs(card.Type, card.Key));
        var to = at + by;
        if (at < 0 || to < 0 || to >= cards.Count)
            return;
        (cards[at], cards[to]) = (cards[to], cards[at]);
        settings.OverviewCards = cards;
    }
}

/// <summary>The kinds of card the app itself offers (their components live in the app).</summary>
public static class CoreCardTypes
{
    public const string OpenFindings = "core.findings";
    public const string BlindSpots = "core.blind-spots";
    public const string AlertsFiring = "core.alerts-firing";
    public const string ProviderIssues = "core.provider-health";
    public const string FirstTrouble = "core.first-trouble";
}
