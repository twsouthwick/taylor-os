using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components.Rendering;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Components.Panes.Layout.Cards;
using TayOs.Images;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class AdaptiveCardTests
{
    [Fact]
    public void BuiltAndParsedCardsRenderTogetherThroughAContributingPane()
    {
        // Arrange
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

        // Act
        var rendered = RenderPane(ui, built, parsed);

        // Assert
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
        // Arrange
        using var ui = new BunitContext();
        var fallback = Parse("""{"type":"Media","url":"https://example.com/tracker.png"}""");
        var text = Card.Create().Text("&lt;b&gt; [Link](https://example.com) ![Image](https://example.com)").Build();

        // Act
        var rendered = RenderPane(ui, fallback, text);

        // Assert
        Assert.Equal("**Unavailable**", rendered.Find(".adaptive-card--fallback").TextContent);
        Assert.Contains("&lt;b&gt;", rendered.Find(".card-text").TextContent);
        Assert.Empty(rendered.FindAll(".adaptive-card a, .adaptive-card img, .adaptive-card b, .adaptive-card strong"));
    }

    [Fact]
    public void RenderingFailureShowsItsOwnFallbackAndLeavesBothNeighbors()
    {
        // Arrange
        using var ui = new BunitContext();
        ui.ComponentFactories.Add(new ThrowingTextBlockFactory());

        // Act
        var rendered = RenderPane(ui,
            Card.Create().Text("Before").Build(),
            Card.Create().Container(Card.Create().Text("Break")).Build("Use the plain result."),
            Card.Create().Text("After").Build());

        // Assert
        Assert.Equal("Use the plain result.", rendered.Find("[data-state=card-error]").TextContent.Trim());
        Assert.Empty(rendered.FindAll("[data-state=control-error]"));
        Assert.Equal(["Before", "After"], rendered.FindAll(".card-text").Select(p => p.TextContent));
    }

    [Fact]
    public void LinksAndRegisteredVerbsWorkEndToEndAndUnknownVerbsAreDisabled()
    {
        // Arrange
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

        // Act
        rendered.Find("button:contains('Archive')").Click();

        // Assert
        var link = rendered.Find(".card-actions a");
        Assert.Equal(("https://example.com/item", "_blank", "noopener noreferrer"),
            (link.GetAttribute("href"), link.GetAttribute("target"), link.GetAttribute("rel")));
        Assert.True(rendered.Find("button:contains('Unknown')").HasAttribute("disabled"));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(("test.archive", "m-1", owner), (request.Verb, request.Data["id"], handler.Users.Single()));
        Assert.Equal("Archived m-1", rendered.Find(".card-action-status[role=status]").TextContent);
    }

    [Fact]
    public void ACardActionUsesTheHandlerReturnedForItsVerb()
    {
        // Arrange
        using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var recording = new RecordingHandler(false);
        ui.AddCurrentUser(owner);
        ui.Services.AddSingleton<ICardActionHandlerResolver>(new SingleVerbResolver(new ScopedHandler(recording)));
        var card = Card.Create().ActionSet(CardAction.Submit("Archive", "test.archive",
            new Dictionary<string, string> { ["id"] = "m-1" })).Build();
        var rendered = RenderActionPane(ui, owner, card);

        // Act
        rendered.Find(".card-actions button").Click();

        // Assert
        Assert.Equal(owner, Assert.Single(recording.Users));
        Assert.Equal("Archived m-1", rendered.Find(".card-action-status[role=status]").TextContent);
    }

    private sealed class SingleVerbResolver(ICardActionHandler handler) : ICardActionHandlerResolver
    {
        public ICardActionHandler? Find(string verb) => verb == handler.Verb ? handler : null;
    }

    [Fact]
    public void WithoutPaneActionsSubmitIsDisabledButLinksStillOpen()
    {
        // Arrange
        using var ui = new BunitContext();
        var card = Card.Create().ActionSet(CardAction.OpenUrl("Open", new Uri("https://example.com")),
            CardAction.Submit("Archive", "test.archive")).Build();

        // Act
        var rendered = RenderPane(ui, card);

        // Assert
        Assert.Equal("https://example.com/", rendered.Find(".card-actions a").GetAttribute("href"));
        Assert.True(rendered.Find(".card-actions button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task DisposingThePaneCancelsARunningAction()
    {
        // Arrange
        using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var handler = AddHandler(ui, owner, wait: true);
        var rendered = RenderActionPane(ui, owner, Card.Create().ActionSet(CardAction.Submit("Archive", "test.archive")).Build());
        var click = rendered.Find(".card-actions button").ClickAsync(new());
        var token = await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var disabledWhileRunning = rendered.Find(".card-actions button").HasAttribute("disabled");

        // Act
        await ui.DisposeComponentsAsync();

        // Assert
        Assert.True(disabledWhileRunning);
        Assert.True(token.IsCancellationRequested);
        await click.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void ACardShownToAPreviousOwnerCannotRunItsActions()
    {
        // Arrange
        using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var handler = AddHandler(ui, owner);
        var rendered = RenderActionPane(ui, owner, Card.Create().ActionSet(CardAction.Submit("Archive", "test.archive")).Build(),
            keepFirstActions: true);
        rendered.Render(parameters => parameters.Add(pane => pane.Context,
            new PaneViewContext([], null, default, default, OwnerId: Guid.NewGuid())));

        // Act
        rendered.Find(".card-actions button").Click();

        // Assert
        Assert.Empty(handler.Requests);
        Assert.Equal("This action isn't available.", rendered.Find(".card-action-status--failed").TextContent);
    }

    [Fact]
    public void RemovingThePaneActionsDisablesTheRenderedCard()
    {
        // Arrange
        using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        AddHandler(ui, owner);
        var rendered = RenderActionPane(ui, owner, Card.Create().ActionSet(CardAction.Submit("Archive", "test.archive")).Build());
        var enabledBefore = !rendered.Find(".card-actions button").HasAttribute("disabled");

        // Act
        rendered.Render(parameters => parameters.Add(pane => pane.WithoutActions, true));

        // Assert
        Assert.True(enabledBefore);
        Assert.True(rendered.Find(".card-actions button").HasAttribute("disabled"));
    }

    [Fact]
    public void ColumnsRenderWeightsAndTonesWithoutCardColors()
    {
        // Arrange
        using var ui = new BunitContext();

        // Act
        var rendered = RenderPane(ui, Parse("""
            {"type":"ColumnSet","columns":[
                {"width":"auto","items":[{"type":"TextBlock","text":"Icon"}]},
                {"width":"2.5","style":"attention","backgroundImage":"https://t.test/p.gif","items":[{"type":"TextBlock","text":"**Body**"}]},
                {"items":[{"type":"Container","items":[{"type":"TextBlock","text":"Nested"}]}]}]}
            """));

        // Assert
        var columns = rendered.FindAll(".card-columns-frame > .card-columns > .card-column");
        Assert.Equal(["Icon", "Body", "Nested"], columns.Select(c => c.TextContent.Trim()));
        Assert.Contains("card-column--auto", columns[0].ClassList);
        Assert.Null(columns[0].GetAttribute("style"));
        Assert.Equal(("--card-column-weight: 2.5", true), (columns[1].GetAttribute("style"), columns[1].ClassList.Contains("card-column--danger")));
        Assert.Equal("--card-column-weight: 1", columns[2].GetAttribute("style"));
        Assert.NotNull(columns[1].QuerySelector("strong"));
        Assert.DoesNotContain("t.test", rendered.Markup);
    }

    [Fact]
    public void FractionalColumnWeightsAreScaledToFillTheRow()
    {
        // Arrange
        using var ui = new BunitContext();

        // Act
        var rendered = RenderPane(ui, Card.Create().Columns(
            (Card.Create().Text("A"), ColumnWidth.Weighted(0.1)), (Card.Create().Text("B"), ColumnWidth.Weighted(0.3))).Build());

        // Assert
        Assert.Equal(["--card-column-weight: 0.25", "--card-column-weight: 0.75"],
            rendered.FindAll(".card-column").Select(c => c.GetAttribute("style")));
    }

    [Fact]
    public void TablesRenderHeaderSemanticsAndPadShortRows()
    {
        // Arrange
        using var ui = new BunitContext();

        // Act
        var rendered = RenderPane(ui,
            Card.Create().Table(["Name", "Role"], ["Ada", "Engineer"], ["Grace"]).Build(),
            Parse("""{"type":"Table","firstRowAsHeader":false,"showGridLines":false,"rows":[{"cells":[{"items":[{"type":"TextBlock","text":"Only"}]}]}]}"""));

        // Assert
        var scroll = rendered.FindAll(".card-table-scroll");
        Assert.Equal(("region", "0", "Table: Name, Role"),
            (scroll[0].GetAttribute("role"), scroll[0].GetAttribute("tabindex"), scroll[0].GetAttribute("aria-label")));
        var headers = scroll[0].QuerySelectorAll("thead th");
        Assert.Equal(["Name", "Role"], headers.Select(th => th.TextContent.Trim()));
        Assert.All(headers, th => Assert.Equal("col", th.GetAttribute("scope")));
        Assert.Equal([["Ada", "Engineer"], ["Grace", ""]],
            scroll[0].QuerySelectorAll("tbody tr").Select(tr => tr.QuerySelectorAll("td").Select(td => td.TextContent.Trim()).ToArray()));
        Assert.Contains("card-table--lines", scroll[0].QuerySelector("table")!.ClassList);
        Assert.Null(scroll[1].QuerySelector("thead"));
        Assert.Equal("Only", scroll[1].QuerySelector("tbody td")!.TextContent.Trim());
        Assert.DoesNotContain("card-table--lines", scroll[1].QuerySelector("table")!.ClassList);
    }

    [Fact]
    public void RichTextRendersRunStylesAndTheTextBlockMarkdownSubset()
    {
        // Arrange
        using var ui = new BunitContext();

        // Act
        var rendered = RenderPane(ui, Parse("""
            {"type":"RichTextBlock","inlines":["Plain *mark* & ",
                {"type":"TextRun","text":"bold","weight":"bolder","underline":true,"color":"attention","highlight":true},
                {"type":"TextRun","text":"**x**","fontType":"monospace","strikethrough":true,"isSubtle":true,"italic":true}]}
            """));

        // Assert
        var paragraph = rendered.Find(".adaptive-card > p.card-text");
        Assert.Equal("Plain mark & bold**x**", paragraph.TextContent.Trim());
        Assert.Equal("mark", paragraph.QuerySelector(":scope > em")!.TextContent);
        Assert.Equal("bold", paragraph.QuerySelector("u > strong")!.TextContent);
        Assert.Equal("**x**", paragraph.QuerySelector("span.card-text--subtle > s > em > code")!.TextContent);
        Assert.Empty(rendered.FindAll(".adaptive-card [style]"));
    }

    [Fact]
    public void ImagesWithoutAnAllowingPolicyShowAltTextAndLoadNothing()
    {
        // Arrange
        using var ui = new BunitContext();

        // Act
        var rendered = RenderPane(ui, Parse("""{"type":"Image","url":"https://tracker.test/pixel.gif","altText":"Sales chart"}"""));

        // Assert
        Assert.Empty(rendered.FindAll("img"));
        var alt = rendered.Find(".card-image-alt");
        Assert.Equal(("Sales chart", "blocked"), (alt.TextContent, alt.GetAttribute("data-state")));
        Assert.DoesNotContain("tracker.test", rendered.Markup);
    }

    [Fact]
    public void ApprovedImagesLoadOnlyFromTheTaylorOsCache()
    {
        // Arrange
        using var ui = new BunitContext();
        var store = AddApprovedImageStore(ui);

        // Act
        var rendered = RenderApprovedImages(ui);

        // Assert
        Assert.Equal(["https://images.test/a.png", "https://other.test/b.png", "https://images.test/missing.png"],
            store.Requests.Select(uri => uri.AbsoluteUri));
        var images = rendered.FindAll("img.card-image");
        Assert.Equal(("/cards/images/a", "Allowed", "no-referrer"),
            (images[0].GetAttribute("src"), images[0].GetAttribute("alt"), images[0].GetAttribute("referrerpolicy")));
        Assert.Contains("card-image--small", images[0].ClassList);
        Assert.Equal("/cards/images/b", images[1].GetAttribute("src"));
        Assert.DoesNotContain("images.test", rendered.Markup);
        Assert.DoesNotContain("proxy.test", rendered.Markup);
        var missing = rendered.Find(".card-image-alt");
        Assert.Equal(("Missing", "failed"), (missing.TextContent, missing.GetAttribute("data-state")));
    }

    [Fact]
    public void ApprovedImagesLoadOnlyFromTheTaylorOsCacheAndFailuresFallBackToAltText()
    {
        // Arrange
        using var ui = new BunitContext();
        var store = AddApprovedImageStore(ui);
        var rendered = RenderApprovedImages(ui);

        // Act
        rendered.Find("img.card-image").TriggerEvent("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());

        // Assert
        Assert.Equal("Proxied", Assert.Single(rendered.FindAll("img")).GetAttribute("alt"));
        Assert.Equal(["Allowed", "Missing"], rendered.FindAll(".card-image-alt[data-state=failed]").Select(alt => alt.TextContent));
        Assert.Equal(4, store.Requests.Count);
    }

    private static FakeImageStore AddApprovedImageStore(BunitContext ui)
    {
        var store = new FakeImageStore();
        ui.Services.AddSingleton(new CardImagePolicy(["images.test", "other.test"], new Uri("https://proxy.test/img")));
        ui.Services.AddSingleton<ICardImageStore>(store);
        ui.AddCurrentUser(Guid.NewGuid());
        return store;
    }

    private static IRenderedComponent<FakeCardPane> RenderApprovedImages(BunitContext ui) =>
        RenderPane(ui,
            Card.Create().Image(new Uri("https://images.test/a.png"), "Allowed", ImageSize.Small)
                .Image(new Uri("https://other.test/b.png"), "Proxied")
                .Image(new Uri("https://images.test/missing.png"), "Missing").Build());

    [Fact]
    public void ASavedAccountImageLoadsThroughTheOwnersHandleLinkAndAModelSlotShowsOnlyAltText()
    {
        // Arrange
        using var ui = new BunitContext();
        var links = new FakeAccountImageLinks();
        ui.Services.AddCascadingValue<ITayOsUser>(services =>
        {
            var user = new TestCurrentUser(Guid.NewGuid(), services);
            user.Features.Set<IAccountImageLinks>(links);
            return user;
        });
        var photo = new AccountImageReference("photos", new ImageRef("asset-1"), "A beach");
        var saved = CardWriter.Save(Card.Create().AccountImage(photo, ImageSize.Small).Build());
        var savedCard = ((CardParseResult.Success)CardParser.Parse(saved.Json, saved.Images)).Card;
        var modelCard = Parse("""{"type":"TayOs.AccountImage","slot":0,"altText":"Borrowed"}""");

        // Act
        var rendered = RenderPane(ui, savedCard, modelCard);

        // Assert
        var image = Assert.Single(rendered.FindAll("img.account-image"));
        Assert.Equal(("/images/v1.asset-1", "A beach", "no-referrer"),
            (image.GetAttribute("src"), image.GetAttribute("alt"), image.GetAttribute("referrerpolicy")));
        Assert.Contains("card-account-image--small", rendered.Markup);
        var alt = rendered.Find(".account-image-alt");
        Assert.Equal(("Borrowed", "blocked"), (alt.TextContent, alt.GetAttribute("data-state")));
        Assert.Equal([photo], links.Requests);
    }

    [Fact]
    public void AnAccountImageThatFailsWithAnUnchangedLinkFallsBackToAltText()
    {
        // Arrange
        using var ui = new BunitContext();
        var links = new FakeAccountImageLinks();
        ui.Services.AddCascadingValue<ITayOsUser>(services =>
        {
            var user = new TestCurrentUser(Guid.NewGuid(), services);
            user.Features.Set<IAccountImageLinks>(links);
            return user;
        });
        var saved = CardWriter.Save(Card.Create().AccountImage(new("photos", new ImageRef("asset-1"), "A beach")).Build());
        var rendered = RenderPane(ui, ((CardParseResult.Success)CardParser.Parse(saved.Json, saved.Images)).Card);

        // Act
        rendered.Find("img.account-image").TriggerEvent("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());

        // Assert
        Assert.Empty(rendered.FindAll("img"));
        Assert.Equal("failed", rendered.Find(".account-image-alt").GetAttribute("data-state"));
        Assert.Equal(2, links.Requests.Count);
    }

    [Fact]
    public void AnAccountImageWithASelectActionOpensItsLinkInANewTab()
    {
        // Arrange
        using var ui = new BunitContext();
        ui.Services.AddCascadingValue<ITayOsUser>(services =>
        {
            var user = new TestCurrentUser(Guid.NewGuid(), services);
            user.Features.Set<IAccountImageLinks>(new FakeAccountImageLinks());
            return user;
        });
        var link = CardAction.OpenUrl("Open in Photos", new Uri("https://photos.example.test/photos/asset-1"));
        var card = Card.Create().AccountImage(new("photos", new ImageRef("asset-1"), "A beach"), selectAction: link)
            .AccountImage(new("photos", new ImageRef("asset-2"), "A lake")).Build();

        // Act
        var rendered = RenderPane(ui, card);

        // Assert
        var anchor = Assert.Single(rendered.FindAll("a.card-account-image-link"));
        Assert.Equal(("https://photos.example.test/photos/asset-1", "_blank", "noopener noreferrer", "A beach. Open in Photos"),
            (anchor.GetAttribute("href"), anchor.GetAttribute("target"), anchor.GetAttribute("rel"), anchor.GetAttribute("aria-label")));
        Assert.Equal("/images/v1.asset-1", anchor.QuerySelector("img.account-image")?.GetAttribute("src"));
        Assert.Equal(2, rendered.FindAll("img.account-image").Count);
    }

    private sealed class FakeAccountImageLinks : IAccountImageLinks
    {
        public List<AccountImageReference> Requests { get; } = [];

        public ValueTask<string?> GetUrlAsync(AccountImageReference image, CancellationToken ct)
        {
            Requests.Add(image);
            return ValueTask.FromResult<string?>($"{IAccountImageLinks.RoutePrefix}/v1.{image.Image.Key}");
        }
    }

    [Fact]
    public void AnExpiredLazyImageGetsOneFreshUrl()
    {
        // Arrange
        using var ui = new BunitContext();
        var store = AddLazyImageStore(ui);
        var rendered = RenderPane(ui, Card.Create().Image(new Uri("https://images.test/fresh.png"), "Radar").Build());
        var first = rendered.Find("img").GetAttribute("src");

        // Act
        rendered.Find("img").TriggerEvent("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());

        // Assert
        Assert.Equal("/cards/images/fresh-1", first);
        Assert.Equal("/cards/images/fresh-2", rendered.Find("img").GetAttribute("src"));
        Assert.Equal(2, store.Requests.Count);
    }

    [Fact]
    public void AnExpiredLazyImageGetsOneFreshUrlBeforeFallingBack()
    {
        // Arrange
        using var ui = new BunitContext();
        var store = AddLazyImageStore(ui);
        var rendered = RenderPane(ui, Card.Create().Image(new Uri("https://images.test/fresh.png"), "Radar").Build());
        rendered.Find("img").TriggerEvent("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());

        // Act
        rendered.Find("img").TriggerEvent("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());

        // Assert
        Assert.Empty(rendered.FindAll("img"));
        Assert.Equal("failed", rendered.Find(".card-image-alt").GetAttribute("data-state"));
        Assert.Equal(2, store.Requests.Count);
    }

    private static FakeImageStore AddLazyImageStore(BunitContext ui)
    {
        var store = new FakeImageStore();
        ui.Services.AddSingleton(new CardImagePolicy(["images.test"]));
        ui.Services.AddSingleton<ICardImageStore>(store);
        ui.AddCurrentUser(Guid.NewGuid());
        return store;
    }

    [Fact]
    public void ImagesStayBlockedWithoutAnImageStore()
    {
        // Arrange
        using var ui = new BunitContext();
        ui.Services.AddSingleton(new CardImagePolicy(["images.test"]));

        // Act
        var rendered = RenderPane(ui, Card.Create().Image(new Uri("https://images.test/a.png"), "Allowed").Build());

        // Assert
        Assert.Empty(rendered.FindAll("img"));
        Assert.Equal("blocked", rendered.Find(".card-image-alt").GetAttribute("data-state"));
    }

    private sealed class FakeImageStore : ICardImageStore
    {
        public List<Uri> Requests { get; } = [];

        public ValueTask<string?> LoadAsync(Uri source, CancellationToken ct)
        {
            Requests.Add(source);
            return ValueTask.FromResult(source.AbsolutePath switch
            {
                "/a.png" => "/cards/images/a",
                "/b.png" => "/cards/images/b",
                "/fresh.png" => $"/cards/images/fresh-{Requests.Count}",
                _ => (string?)null,
            });
        }
    }

    private static RecordingHandler AddHandler(BunitContext ui, Guid owner, bool wait = false)
    {
        var handler = new RecordingHandler(wait);
        ui.AddCurrentUser(owner);
        ui.Services.AddScoped<ICardActionHandler>(_ => new ScopedHandler(handler));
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

    private sealed class ScopedHandler(RecordingHandler recording) : ICardActionHandler
    {
        public string Verb => "test.archive";

        public async Task<CardActionResult> RunAsync(ITayOsUser user, CardActionRequest request, CancellationToken cancellationToken)
        {
            recording.Requests.Add(request);
            recording.Users.Add(user.Id);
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
