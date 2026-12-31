using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class PageBlockCatalogTests
{
    [Fact]
    public async Task AdaptsPaneControlsOwnerBlocksAndTodayCardsInOrder()
    {
        // Arrange
        var digest = new PaneTextControl("inbox-digest", PaneRegion.Side, "Digest");
        var later = new FakeTodayCard("card-later", 5, "Later card");
        var sooner = new FakeTodayCard("card-sooner", 1, "Sooner card");

        // Act
        var catalog = new PageBlockCatalog(
            [new FakePane("Mail", digest), new FakePane("Tasks")],
            [new FakeBlock("weather.forecast")],
            [later, sooner],
            NullLogger<PageBlockCatalog>.Instance);

        // Assert
        Assert.Equal(["inbox-digest", "weather.forecast", "card-sooner", "card-later"], catalog.Blocks.Select(block => block.Info.Id));
        var pane = Assert.IsType<PaneControlPageBlock>(catalog.Find("inbox-digest"));
        Assert.Same(digest, pane.Control);
        Assert.Equal("Mail", pane.Info.Title);
        var card = Assert.IsType<CardPageBlock>(catalog.Find("card-sooner"));
        Assert.Equal(new PageBlockInfo("card-sooner", "Sooner card"), card.Info);
        Assert.Equal(sooner.FallbackText, card.Block.FallbackText);
        Assert.Equal(sooner.RefreshTopics, card.Block.RefreshTopics);
        Assert.Same(sooner.Card, await card.Block.GetCardAsync(new TestCurrentUser(Guid.NewGuid(), new ServiceCollection().BuildServiceProvider()), default));
        Assert.Null(catalog.Find("missing"));
    }

    [Fact]
    public void SkipsBlocksWithInvalidOrDuplicateIds()
    {
        // Arrange
        var panes = new[] { new FakePane("Mail", new PaneTextControl("shared", PaneRegion.Side, "First"), new PaneTextControl("not valid", PaneRegion.Side, "x")) };
        IPageBlock[] blocks = [new FakeBlock("shared"), new FakeBlock("")];
        ITodayCardContributor[] cards = [new FakeTodayCard("shared", 0, "Duplicate")];

        // Act
        var catalog = new PageBlockCatalog(panes, blocks, cards, NullLogger<PageBlockCatalog>.Instance);

        // Assert
        var only = Assert.Single(catalog.Blocks);
        Assert.IsType<PaneControlPageBlock>(only);
        Assert.Same(only, catalog.Find("shared"));
    }

    private sealed class FakePane(string title, params PaneControl[] controls) : IPaneView
    {
        public string Id => title.ToLowerInvariant();
        public string Title => title;
        public string Icon => "•";
        public RenderFragment<PaneViewContext> Content => _ => _ => { };
        public IEnumerable<PaneControl> TodayControls => controls;
    }

    private sealed class FakeBlock(string id) : IPageBlock
    {
        public PageBlockInfo Info => new(id, id);
        public IReadOnlyList<ChangeTopic> RefreshTopics => [];
        public string FallbackText => "Unavailable.";
        public Task<Card?> GetCardAsync(ITayOsUser user, CancellationToken cancellationToken) => Task.FromResult<Card?>(null);
    }

    private sealed class FakeTodayCard(string id, int order, string title) : ITodayCardContributor
    {
        public Card Card { get; } = Card.Create().Text(title).Build();
        public string Id => id;
        public string Title => title;
        public TodayCardPlacement Placement => TodayCardPlacement.Side;
        public int Order => order;
        public IReadOnlyList<ChangeTopic> RefreshTopics { get; } = [new("fake-topic")];
        public string FallbackText => $"{title} unavailable.";
        public Task<Card?> GetCardAsync(CancellationToken cancellationToken) => Task.FromResult<Card?>(Card);
    }
}
