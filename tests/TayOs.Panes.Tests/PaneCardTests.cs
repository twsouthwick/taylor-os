using Bunit;
using TayOs.Components.Panes.Layout;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class PaneCardTests
{
    [Fact]
    public async Task CollapsingACardHidesItsBodyAndKeepsItsHeadingAndCount()
    {
        // Arrange
        await using var ui = new BunitContext();
        var (_, write) = SetupCardPreferences(ui);
        var card = RenderCard(ui, "jobs-heading");
        var toggle = card.Find(".pane-card__toggle");

        // Act
        await toggle.ClickAsync(new());

        // Assert
        Assert.Equal("false", card.Find(".pane-card__toggle").GetAttribute("aria-expanded"));
        Assert.Equal("jobs-heading-body", card.Find(".pane-card__toggle").GetAttribute("aria-controls"));
        Assert.True(card.Find("#jobs-heading-body").HasAttribute("hidden"));
        Assert.Equal("6", card.Find("#jobs-heading .pane-card__count").TextContent);
        Assert.Equal("false", Assert.Single(write.Invocations).Arguments[1]);
    }

    [Theory]
    [InlineData("jobs-heading", true)]
    [InlineData("sources-heading", false)]
    public async Task CollapseKeepsHeadingAndCountAndRestoresOnlyTheMatchingCard(string headingId, bool collapsed)
    {
        // Arrange
        await using var ui = new BunitContext();
        var (read, write) = SetupCardPreferences(ui);
        ui.JSInterop.Setup<string?>("localStorage.getItem", "tayos.dashboard.disclosure.sources-heading-body").SetResult(null);
        var first = RenderCard(ui, "jobs-heading");
        await first.Find(".pane-card__toggle").ClickAsync(new());
        read.SetResult((string)write.Invocations.Single().Arguments[1]!);

        // Act
        var card = RenderCard(ui, headingId);

        // Assert
        Assert.Equal(collapsed, card.Find($"#{headingId}-body").HasAttribute("hidden"));
        Assert.Equal(collapsed ? "false" : "true", card.Find(".pane-card__toggle").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task HeaderActionsStayUsableWhenTheCardIsCollapsed()
    {
        // Arrange
        await using var ui = new BunitContext();
        ui.JSInterop.Setup<string?>("localStorage.getItem", "tayos.dashboard.disclosure.sources-heading-body").SetResult("false");

        // Act
        var card = ui.Render<PaneCard>(parameters => parameters.Add(c => c.HeadingId, "sources-heading")
            .Add(c => c.Title, "Calendars").Add(c => c.Collapsible, true)
            .Add(c => c.HeaderActions, "<button class=\"refresh\">Refresh</button>")
            .AddChildContent("<p>Card body</p>"));

        // Assert
        card.WaitForAssertion(() => Assert.True(card.Find("#sources-heading-body").HasAttribute("hidden")));
        Assert.NotNull(card.Find(".pane-card__header > .pane-card__actions > .refresh"));
        Assert.Empty(card.FindAll("#sources-heading-body .refresh"));
    }

    [Fact]
    public async Task HeaderActionsRenderInTheHeaderOfANonCollapsibleCard()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var plain = ui.Render<PaneCard>(parameters => parameters.Add(c => c.HeadingId, "plain-heading").Add(c => c.Title, "Plain")
            .Add(c => c.HeaderActions, "<button class=\"refresh\">Refresh</button>").AddChildContent("<p>Card body</p>"));

        // Assert
        Assert.NotNull(plain.Find(".pane-card__header > .pane-card__actions > .refresh"));
    }

    [Fact]
    public async Task ListShowsTheFirstFiveItemsAndAnExpandToggle()
    {
        // Arrange
        await using var ui = new BunitContext();
        SetupListPreferences(ui);

        // Act
        var list = RenderList(ui, [1, 2, 3, 4, 5, 6, 7]);

        // Assert
        Assert.Equal(["1", "2", "3", "4", "5"], list.FindAll("#job-rows span").Select(row => row.TextContent));
        var toggle = list.Find("button");
        Assert.Equal("job-rows", toggle.GetAttribute("aria-controls"));
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        Assert.Equal("Show all 7 (2 more)", toggle.GetAttribute("aria-label"));
    }

    [Fact]
    public async Task ExpandingAListShowsAllItemsAndSavesTheExpansion()
    {
        // Arrange
        await using var ui = new BunitContext();
        var (_, expand, _) = SetupListPreferences(ui);
        var list = RenderList(ui, [1, 2, 3, 4, 5, 6, 7]);

        // Act
        await list.Find("button").ClickAsync(new());

        // Assert
        Assert.Equal(7, list.FindAll("#job-rows span").Count);
        Assert.Equal("Show fewer", list.Find("button").TextContent);
        Assert.Equal("true", list.Find("button").GetAttribute("aria-expanded"));
        Assert.Equal("true", Assert.Single(expand.Invocations).Arguments[1]);
    }

    [Fact]
    public async Task ListLimitsRenderedItemsAndRemembersExpansion()
    {
        // Arrange
        await using var ui = new BunitContext();
        var (read, expand, _) = SetupListPreferences(ui);
        await RenderList(ui, [1, 2, 3, 4, 5, 6, 7]).Find("button").ClickAsync(new());
        read.SetResult((string)expand.Invocations.Single().Arguments[1]!);

        // Act
        var reloaded = RenderList(ui, [1, 2, 3, 4, 5, 6, 7]);

        // Assert
        Assert.Equal(7, reloaded.FindAll("#job-rows span").Count);
    }

    [Fact]
    public async Task CollapsingARestoredExpandedListShowsFiveItemsAndSavesTheChange()
    {
        // Arrange
        await using var ui = new BunitContext();
        var (read, _, shrink) = SetupListPreferences(ui);
        read.SetResult("true");
        var reloaded = RenderList(ui, [1, 2, 3, 4, 5, 6, 7]);
        reloaded.WaitForState(() => reloaded.FindAll("#job-rows span").Count == 7);

        // Act
        await reloaded.Find("button").ClickAsync(new());

        // Assert
        Assert.Equal(5, reloaded.FindAll("#job-rows span").Count);
        Assert.Single(shrink.Invocations);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task ListOnlyOffersExpansionAboveItsConfiguredLimit(int count, bool overflow)
    {
        // Arrange
        await using var ui = new BunitContext();
        SetupPreferences(ui);

        // Act
        var list = RenderList(ui, Enumerable.Range(1, count).ToArray(), limit: 2);

        // Assert
        Assert.Equal(2, list.FindAll("#job-rows span").Count);
        Assert.Equal(overflow, list.FindAll("button").Count == 1);
    }

    internal static void SetupPreferences(BunitContext ui)
    {
        ui.JSInterop.Setup<string?>("localStorage.getItem", call => call.Arguments[0] is string key &&
            key.StartsWith("tayos.dashboard.disclosure.", StringComparison.Ordinal)).SetResult(null);
        ui.JSInterop.SetupVoid("localStorage.setItem", call => call.Arguments[0] is string key &&
            key.StartsWith("tayos.dashboard.disclosure.", StringComparison.Ordinal)).SetVoidResult();
    }

    private static (JSRuntimeInvocationHandler<string?> Read, JSRuntimeInvocationHandler Write) SetupCardPreferences(BunitContext ui)
    {
        const string key = "tayos.dashboard.disclosure.jobs-heading-body";
        var read = ui.JSInterop.Setup<string?>("localStorage.getItem", key);
        read.SetResult(null);
        var write = ui.JSInterop.SetupVoid("localStorage.setItem", key, "false");
        write.SetVoidResult();
        return (read, write);
    }

    private static (JSRuntimeInvocationHandler<string?> Read, JSRuntimeInvocationHandler Expand, JSRuntimeInvocationHandler Shrink) SetupListPreferences(BunitContext ui)
    {
        const string key = "tayos.dashboard.disclosure.job-rows";
        var read = ui.JSInterop.Setup<string?>("localStorage.getItem", key);
        read.SetResult(null);
        var expand = ui.JSInterop.SetupVoid("localStorage.setItem", key, "true");
        expand.SetVoidResult();
        var shrink = ui.JSInterop.SetupVoid("localStorage.setItem", key, "false");
        shrink.SetVoidResult();
        return (read, expand, shrink);
    }

    private static IRenderedComponent<PaneCard> RenderCard(BunitContext ui, string headingId) =>
        ui.Render<PaneCard>(parameters => parameters.Add(card => card.HeadingId, headingId)
            .Add(card => card.Title, "Jobs").Add(card => card.Count, 6).Add(card => card.Collapsible, true)
            .AddChildContent("<p>Card body</p>"));

    private static IRenderedComponent<PaneCardList<int>> RenderList(BunitContext ui, int[] items, int? limit = null) =>
        ui.Render<PaneCardList<int>>(parameters =>
        {
            parameters.Add(list => list.ListId, "job-rows").Add(list => list.Items, items)
                .Add(list => list.ChildContent, rows => builder =>
                {
                    foreach (var row in rows)
                    {
                        builder.OpenElement(0, "span");
                        builder.AddContent(1, row);
                        builder.CloseElement();
                    }
                });
            if (limit is { } value)
                parameters.Add(list => list.Limit, value);
        });
}
