using TayOs.Models;
using TayOs.Services;

namespace TayOs.Cards;

/// <summary>A placement in Today that modules can target without referencing the panes assembly.</summary>
public enum TodayCardPlacement
{
    Top,
    Primary,
    Main,
    Side,
}

/// <summary>
/// Supplies one owner's card to Today. Register contributors as scoped services. Implementations read the handed user's
/// stores and capabilities; owner IDs are never supplied by the pane.
/// </summary>
public interface ITodayCardContributor
{
    /// <summary>A stable ID, unique across all cards contributed to Today.</summary>
    string Id { get; }

    /// <summary>The card's name in the page builder's block picker.</summary>
    string Title => Id;

    TodayCardPlacement Placement { get; }

    /// <summary>Order within the placement; equal orders retain contributor registration order.</summary>
    int Order { get; }

    /// <summary>Only changes to these topics reload this card.</summary>
    IReadOnlyList<ChangeTopic> RefreshTopics { get; }

    /// <summary>Plain-text content shown if the card cannot be built or rendered.</summary>
    string FallbackText { get; }

    /// <summary>Builds the card in the contributor's current-user scope, or returns null when it has no content.</summary>
    Task<Card?> GetCardAsync(CancellationToken cancellationToken) => Task.FromResult<Card?>(null);

    /// <summary>
    /// Builds the card for <paramref name="user"/>, the owner Today opened, or returns null when it has no content. Override
    /// it to read that owner's stores and features; the default calls <see cref="GetCardAsync(CancellationToken)"/>.
    /// </summary>
    Task<Card?> GetCardAsync(ITayOsUser user, CancellationToken cancellationToken) => GetCardAsync(cancellationToken);
}
