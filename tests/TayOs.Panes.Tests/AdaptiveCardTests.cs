using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components.Rendering;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Components.Panes.Layout.Cards;
using TayOs.Services;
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

    [Fact]
    public void LinksAndRegisteredVerbsWorkEndToEndAndUnknownVerbsAreDisabled()
    {
        using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var handler = AddHandler(ui, owner);
        var card = Parse("""
            {"type":"ActionSet","actions":[
                {"type":"Action.OpenUrl","title":"Open source","url":"https://example.com/item"},
                {"type":"Action.Execute","title":"Archive","verb":"test.archive","data":{"id":"m-1"}},
                {"type":"Action.Submit","title":"Unknown","verb":"test.unknown"}]}
            """);
        var rendered = RenderActionPane(ui, owner, card);

        var link = rendered.Find(".card-actions a");
        Assert.Equal(("https://example.com/item", "_blank", "noopener noreferrer"),
            (link.GetAttribute("href"), link.GetAttribute("target"), link.GetAttribute("rel")));
        Assert.True(rendered.Find("button:contains('Unknown')").HasAttribute("disabled"));

        rendered.Find("button:contains('Archive')").Click();

        var request = Assert.Single(handler.Requests);
        Assert.Equal(("test.archive", "m-1", owner), (request.Verb, request.Data["id"], handler.Users.Single()));
        Assert.Equal("Archived m-1", rendered.Find(".card-action-status[role=status]").TextContent);
    }

    [Fact]
    public void WithoutPaneActionsSubmitIsDisabledButLinksStillOpen()
    {
        using var ui = new BunitContext();
        var card = Card.Create().ActionSet(CardAction.OpenUrl("Open", new Uri("https://example.com")),
            CardAction.Submit("Archive", "test.archive")).Build();
        var rendered = RenderPane(ui, card);

        Assert.Equal("https://example.com/", rendered.Find(".card-actions a").GetAttribute("href"));
        Assert.True(rendered.Find(".card-actions button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task DisposingThePaneCancelsARunningAction()
    {
        using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var handler = AddHandler(ui, owner, wait: true);
        var rendered = RenderActionPane(ui, owner, Card.Create().ActionSet(CardAction.Submit("Archive", "test.archive")).Build());

        var click = rendered.Find(".card-actions button").ClickAsync(new());
        var token = await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(rendered.Find(".card-actions button").HasAttribute("disabled"));

        await ui.DisposeComponentsAsync();

        Assert.True(token.IsCancellationRequested);
        await click.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void ACardShownToAPreviousOwnerCannotRunItsActions()
    {
        using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var handler = AddHandler(ui, owner);
        var rendered = RenderActionPane(ui, owner, Card.Create().ActionSet(CardAction.Submit("Archive", "test.archive")).Build(),
            keepFirstActions: true);

        rendered.Render(parameters => parameters.Add(pane => pane.Context,
            new PaneViewContext([], null, default, default, OwnerId: Guid.NewGuid())));
        rendered.Find(".card-actions button").Click();

        Assert.Empty(handler.Requests);
        Assert.Equal("This action isn't available.", rendered.Find(".card-action-status--failed").TextContent);
    }

    [Fact]
    public void RemovingThePaneActionsDisablesTheRenderedCard()
    {
        using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        AddHandler(ui, owner);
        var rendered = RenderActionPane(ui, owner, Card.Create().ActionSet(CardAction.Submit("Archive", "test.archive")).Build());
        Assert.False(rendered.Find(".card-actions button").HasAttribute("disabled"));

        rendered.Render(parameters => parameters.Add(pane => pane.WithoutActions, true));

        Assert.True(rendered.Find(".card-actions button").HasAttribute("disabled"));
    }

    private static RecordingHandler AddHandler(BunitContext ui, Guid owner, bool wait = false)
    {
        var handler = new RecordingHandler(wait);
        ui.AddCurrentUser(owner);
        ui.Services.AddScoped<ICurrentUser>(_ => new TestCurrentUser(owner));
        ui.Services.AddScoped<ICardActionHandler>(services => new ScopedHandler(handler, services.GetRequiredService<ICurrentUser>()));
        return handler;
    }

    private static IRenderedComponent<FakeActionPane> RenderActionPane(BunitContext ui, Guid owner, Card card, bool keepFirstActions = false) =>
        ui.Render<FakeActionPane>(parameters => parameters
            .Add(pane => pane.Title, "Cards")
            .Add(pane => pane.Context, new PaneViewContext([], null, default, default, OwnerId: owner))
            .Add(pane => pane.Card, card)
            .Add(pane => pane.KeepFirstActions, keepFirstActions));

    public sealed class FakeActionPane : ControlPane
    {
        private PaneCardActions? _first;

        [Parameter] public Card Card { get; set; } = default!;
        [Parameter] public bool KeepFirstActions { get; set; }
        [Parameter] public bool WithoutActions { get; set; }

        protected override IEnumerable<PaneControl> DescribeControls()
        {
            var actions = WithoutActions ? null : KeepFirstActions ? _first ??= CardActions : CardActions;
            yield return new PaneCardControl("card", PaneRegion.Main, Card) { Actions = actions };
        }
    }

    private sealed class RecordingHandler(bool wait)
    {
        public List<CardActionRequest> Requests { get; } = [];
        public List<Guid> Users { get; } = [];
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Wait => wait;
    }

    private sealed class ScopedHandler(RecordingHandler recording, ICurrentUser user) : ICardActionHandler
    {
        public string Verb => "test.archive";

        public async Task<CardActionResult> RunAsync(CardActionRequest request, CancellationToken cancellationToken)
        {
            recording.Requests.Add(request);
            recording.Users.Add(user.User.Id);
            recording.Started.TrySetResult(cancellationToken);
            if (recording.Wait)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return CardActionResult.Done($"Archived {request.Data.GetValueOrDefault("id")}");
        }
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
