using Bunit;
using TayOs.Components.Panes.Layout;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class PaneCardTests
{
    [Fact]
    public async Task CollapseKeepsHeadingAndCountAndRestoresOnlyTheMatchingCard()
    {
        await using var ui = new BunitContext();
        const string key = "tayos.dashboard.disclosure.jobs-heading-body";
        var read = ui.JSInterop.Setup<string?>("localStorage.getItem", key);
        read.SetResult(null);
        var write = ui.JSInterop.SetupVoid("localStorage.setItem", key, "false");
        write.SetVoidResult();
        var first = RenderCard(ui, "jobs-heading");

        var toggle = first.Find(".pane-card__toggle");
        Assert.Equal("true", toggle.GetAttribute("aria-expanded"));
        Assert.Equal("jobs-heading-body", toggle.GetAttribute("aria-controls"));
        await toggle.ClickAsync(new());
        Assert.Equal("false", first.Find(".pane-card__toggle").GetAttribute("aria-expanded"));
        Assert.True(first.Find("#jobs-heading-body").HasAttribute("hidden"));
        Assert.Equal("6", first.Find("#jobs-heading .pane-card__count").TextContent);

        read.SetResult((string)Assert.Single(write.Invocations).Arguments[1]!);
        var reloaded = RenderCard(ui, "jobs-heading");
        Assert.True(reloaded.Find("#jobs-heading-body").HasAttribute("hidden"));

        ui.JSInterop.Setup<string?>("localStorage.getItem", "tayos.dashboard.disclosure.sources-heading-body").SetResult(null);
        var other = RenderCard(ui, "sources-heading");
        Assert.False(other.Find("#sources-heading-body").HasAttribute("hidden"));
    }

    [Fact]
    public async Task HeaderActionsStayUsableWhenTheCardIsCollapsed()
    {
        await using var ui = new BunitContext();
        ui.JSInterop.Setup<string?>("localStorage.getItem", "tayos.dashboard.disclosure.sources-heading-body").SetResult("false");
        var card = ui.Render<PaneCard>(parameters => parameters.Add(c => c.HeadingId, "sources-heading")
            .Add(c => c.Title, "Calendars").Add(c => c.Collapsible, true)
            .Add(c => c.HeaderActions, "<button class=\"refresh\">Refresh</button>")
            .AddChildContent("<p>Card body</p>"));

        card.WaitForAssertion(() => Assert.True(card.Find("#sources-heading-body").HasAttribute("hidden")));
        Assert.NotNull(card.Find(".pane-card__header > .pane-card__actions > .refresh"));
        Assert.Empty(card.FindAll("#sources-heading-body .refresh"));

        var plain = ui.Render<PaneCard>(parameters => parameters.Add(c => c.HeadingId, "plain-heading").Add(c => c.Title, "Plain")
            .Add(c => c.HeaderActions, "<button class=\"refresh\">Refresh</button>").AddChildContent("<p>Card body</p>"));
        Assert.NotNull(plain.Find(".pane-card__header > .pane-card__actions > .refresh"));
    }

    [Fact]
    public async Task ListLimitsRenderedItemsAndRemembersExpansion()
    {
        await using var ui = new BunitContext();
        const string key = "tayos.dashboard.disclosure.job-rows";
        var read = ui.JSInterop.Setup<string?>("localStorage.getItem", key);
        read.SetResult(null);
        var expand = ui.JSInterop.SetupVoid("localStorage.setItem", key, "true");
        expand.SetVoidResult();
        var shrink = ui.JSInterop.SetupVoid("localStorage.setItem", key, "false");
        shrink.SetVoidResult();

        var list = RenderList(ui, [1, 2, 3, 4, 5, 6, 7]);
        Assert.Equal(["1", "2", "3", "4", "5"], list.FindAll("#job-rows span").Select(row => row.TextContent));
        var toggle = list.Find("button");
        Assert.Equal("job-rows", toggle.GetAttribute("aria-controls"));
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        Assert.Equal("Show all 7 (2 more)", toggle.GetAttribute("aria-label"));
        await toggle.ClickAsync(new());
        Assert.Equal(7, list.FindAll("#job-rows span").Count);
        Assert.Equal("Show fewer", list.Find("button").TextContent);
        Assert.Equal("true", list.Find("button").GetAttribute("aria-expanded"));

        read.SetResult((string)Assert.Single(expand.Invocations).Arguments[1]!);
        var reloaded = RenderList(ui, [1, 2, 3, 4, 5, 6, 7]);
        Assert.Equal(7, reloaded.FindAll("#job-rows span").Count);
        await reloaded.Find("button").ClickAsync(new());
        Assert.Equal(5, reloaded.FindAll("#job-rows span").Count);
        Assert.Single(shrink.Invocations);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task ListOnlyOffersExpansionAboveItsConfiguredLimit(int count, bool overflow)
    {
        await using var ui = new BunitContext();
        SetupPreferences(ui);

        var list = RenderList(ui, Enumerable.Range(1, count).ToArray(), limit: 2);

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
