using Microsoft.Extensions.Logging;
using TayOs.Cards;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>A block the page builder can place, identified by <see cref="PageBlockInfo.Id"/>.</summary>
public abstract record PageBlockEntry(PageBlockInfo Info);

/// <summary>A block a pane descriptor renders with its own typed control.</summary>
public sealed record PaneControlPageBlock(PageBlockInfo Info, PaneControl Control) : PageBlockEntry(Info);

/// <summary>A block an owner builds as a card in the current user's scope.</summary>
public sealed record CardPageBlock(IPageBlock Block) : PageBlockEntry(Block.Info);

internal sealed record TypedPageBlock(PageBlockInfo Info) : PageBlockEntry(Info);

internal interface ITypedPageBlockSource
{
    IEnumerable<PageBlockInfo> PageBlocks { get; }
}

/// <summary>
/// Every block the current user's pages can place: pane contributions (<see cref="IPaneView.TodayControls"/>), then
/// owner blocks registered with <c>AddPageBlock</c>, then <see cref="ITodayCardContributor"/> cards by their order.
/// Blocks with a missing, invalid or duplicate ID are skipped.
/// </summary>
public sealed class PageBlockCatalog
{
    private readonly Dictionary<string, PageBlockEntry> _byId = new(StringComparer.Ordinal);

    public PageBlockCatalog(IEnumerable<IPaneView> panes, IEnumerable<IPageBlock> blocks,
        IEnumerable<ITodayCardContributor> todayCards, ILogger<PageBlockCatalog> logger)
    {
        var entries = new List<PageBlockEntry>();
        foreach (var pane in panes)
        {
            if (pane is ITypedPageBlockSource source)
            {
                foreach (var info in source.PageBlocks)
                    Add(new TypedPageBlock(info));
            }
            foreach (var control in pane.TodayControls)
                Add(new PaneControlPageBlock(new(control.Id, pane.Title), control));
        }
        foreach (var block in blocks)
            Add(new CardPageBlock(block));
        foreach (var card in todayCards.OrderBy(card => card.Order))
        {
            if (!Enum.IsDefined(card.Placement))
            {
                logger.LogWarning("Skipping Today card {CardId} with an invalid placement.", card.Id);
                continue;
            }
            Add(new CardPageBlock(new TodayCardPageBlock(card)));
        }
        Blocks = entries;

        void Add(PageBlockEntry entry)
        {
            if (!PageLayout.IsValidBlockId(entry.Info.Id) || !_byId.TryAdd(entry.Info.Id, entry))
            {
                logger.LogWarning("Skipping a page block with a missing, invalid or duplicate ID: {BlockId}", entry.Info.Id);
                return;
            }
            entries.Add(entry);
        }
    }

    public IReadOnlyList<PageBlockEntry> Blocks { get; }

    public PageBlockEntry? Find(string blockId) => _byId.GetValueOrDefault(blockId);

    /// <summary>
    /// Adapts a Today card contributor so pages can place its card like any owner block. Contributors already run in the
    /// signed-in user's scope, so the handed user isn't passed on.
    /// </summary>
    internal sealed class TodayCardPageBlock(ITodayCardContributor card) : IPageBlock
    {
        public PageBlockInfo Info { get; } = new(card.Id, card.Title);
        public IReadOnlyList<ChangeTopic> RefreshTopics => card.RefreshTopics;
        public string FallbackText => card.FallbackText;
        public TodayCardPlacement Placement => card.Placement;
        public int Order => card.Order;
        public Task<Card?> GetCardAsync(ITayOsUser user, CancellationToken cancellationToken) => card.GetCardAsync(cancellationToken);
    }
}
