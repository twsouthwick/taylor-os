using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Components.Panes.Layout.Cards;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class AdaptiveCardTests
{
    [Fact]
    public void BuiltAndParsedCardsRenderTogetherThroughAContributingPane()
    {
        using var ui = new BunitContext();
        var built = Card.Create().Text("**Daily** briefing", heading: true)
            .Facts(new Fact("Unread", "`12`")).Build();
        var parsed = Parse("""
            {"type":"Container","style":"good","backgroundColor":"red","items":[
                {"type":"Container","style":"emphasis","items":[
                    {"type":"TextBlock","isSubtle":true,"color":"attention","text":"*Synced* & ready"}
                ]}
            ]}
            """);
        var rendered = RenderPane(ui, built, parsed);

        Assert.Equal(2, rendered.FindAll(".adaptive-card").Count);
        Assert.Equal("Daily", rendered.Find(".adaptive-card h3 strong").TextContent);
        Assert.Equal("Unread", rendered.Find(".card-facts dt").TextContent);
        Assert.Equal("12", rendered.Find(".card-facts dd code").TextContent);
        Assert.Equal("Synced", rendered.Find(".card-container--success .card-container--emphasis .card-text--subtle em").TextContent);
        Assert.Equal("Synced & ready", rendered.Find(".card-text--subtle").TextContent);
        Assert.Empty(rendered.FindAll(".adaptive-card [style], .card-text--danger"));
    }

    [Fact]
    public void UnknownElementsShowPlainFallbackWithoutActivatingMarkup()
    {
        using var ui = new BunitContext();
        var fallback = Parse("""{"type":"Image","url":"https://example.com/tracker.png"}""");
        var text = Card.Create().Text("&lt;b&gt; [Link](https://example.com) ![Image](https://example.com)").Build();
        var rendered = RenderPane(ui, fallback, text);

        Assert.Equal("**Unavailable**", rendered.Find(".adaptive-card--fallback").TextContent);
        Assert.Contains("&lt;b&gt;", rendered.Find(".card-text").TextContent);
        Assert.Empty(rendered.FindAll(".adaptive-card a, .adaptive-card img, .adaptive-card b, .adaptive-card strong"));
    }

    [Fact]
    public void RenderingFailureShowsItsOwnFallbackAndLeavesBothNeighbors()
    {
        using var ui = new BunitContext();
        ui.ComponentFactories.Add(new ThrowingTextBlockFactory());
        var rendered = RenderPane(ui,
            Card.Create().Text("Before").Build(),
            Card.Create().Container(Card.Create().Text("Break")).Build("Use the plain result."),
            Card.Create().Text("After").Build());

        Assert.Equal("Use the plain result.", rendered.Find("[data-state=card-error]").TextContent.Trim());
        Assert.Empty(rendered.FindAll("[data-state=control-error]"));
        Assert.Equal(["Before", "After"], rendered.FindAll(".card-text").Select(p => p.TextContent));
    }

    private static Card Parse(string element) => Assert.IsType<CardParseResult.Success>(CardParser.Parse(
        $$"""{"type":"AdaptiveCard","version":"1.5","fallbackText":"**Unavailable**","body":[{{element}}]}""")).Card;

    private static IRenderedComponent<FakeCardPane> RenderPane(BunitContext ui, params Card[] cards) =>
        ui.Render<FakeCardPane>(parameters => parameters
            .Add(pane => pane.Title, "Cards")
            .Add(pane => pane.Context, new PaneViewContext([], null, default, default))
            .Add(pane => pane.Cards, cards));

    public sealed class FakeCardPane : ControlPane
    {
        [Parameter] public Card[] Cards { get; set; } = [];

        protected override IEnumerable<PaneControl> DescribeControls() =>
            Cards.Select((card, index) => new PaneCardControl($"card-{index}", PaneRegion.Main, card));
    }

    private sealed class ThrowingTextBlockFactory : IComponentFactory
    {
        public bool CanCreate(Type componentType) => componentType == typeof(CardTextBlockView);
        public IComponent Create(Type componentType) => new ThrowingTextBlock();
    }

    private sealed class ThrowingTextBlock : CardTextBlockView
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (Block.Text == "Break")
                throw new InvalidOperationException("Synthetic card renderer failure.");
            base.BuildRenderTree(builder);
        }
    }
}
