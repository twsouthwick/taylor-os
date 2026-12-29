using TayOs.Cards;
using TayOs.Models;

namespace TayOs.Pages;

/// <summary>What the page builder shows for a block before it loads, such as in the block picker.</summary>
/// <param name="Id">A stable ID, unique across every page block; see <see cref="PageLayout.IsValidBlockId"/>.</param>
public sealed record PageBlockInfo(string Id, string Title, string? Description = null);

/// <summary>
/// A dashboard-sized block an owner contributes to the page builder, which Today and Newspaper can place in their layouts.
/// Register implementations with <c>AddPageBlock&lt;T&gt;()</c> as scoped services so they read the current user's
/// stores and capabilities; owner IDs are never supplied by the page.
/// </summary>
public interface IPageBlock
{
    PageBlockInfo Info { get; }

    /// <summary>Only changes to these topics reload this block.</summary>
    IReadOnlyList<ChangeTopic> RefreshTopics { get; }

    /// <summary>Plain-text content shown if the block cannot be built or rendered.</summary>
    string FallbackText { get; }

    /// <summary>Builds the block in the current-user scope, or returns null when it's unavailable to this owner.</summary>
    Task<Card?> GetCardAsync(CancellationToken cancellationToken);
}
