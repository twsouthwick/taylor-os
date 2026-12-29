using TayOs.Cards;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Pages;

/// <summary>What the page builder shows for a block before it loads, such as in the block picker.</summary>
/// <param name="Id">A stable ID, unique across every page block; see <see cref="PageLayout.IsValidBlockId"/>.</param>
public sealed record PageBlockInfo(string Id, string Title, string? Description = null);

/// <summary>
/// A dashboard-sized block an owner contributes to the page builder, which Today and Newspaper can place in their layouts.
/// Register implementations with <c>AddPageBlock&lt;T&gt;()</c>. The page hands each load its opened user, so blocks read
/// that owner's stores and features from it rather than injecting owner services or taking an owner ID.
/// </summary>
public interface IPageBlock
{
    PageBlockInfo Info { get; }

    /// <summary>Only changes to these topics reload this block.</summary>
    IReadOnlyList<ChangeTopic> RefreshTopics { get; }

    /// <summary>Plain-text content shown if the block cannot be built or rendered.</summary>
    string FallbackText { get; }

    /// <summary>Builds the block for <paramref name="user"/>, or returns null when it's unavailable to that owner.</summary>
    Task<Card?> GetCardAsync(ITayOsUser user, CancellationToken cancellationToken);
}
