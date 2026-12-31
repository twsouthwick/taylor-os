using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Cards;
using TayOs.Pages;
using Xunit;

namespace TayOs.Panes.Tests.Today;

public sealed partial class TodayTabTests
{
    private static readonly PageLayout NowNext = new([new PageRow([new PageColumn(["today-now-next"])])]);

    [Fact]
    public async Task ACustomPageRendersItsLayoutInItsStyleUnderItsTitle()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context, new CustomPage("p1", "Mornings", "clock", "newspaper", 0, false, NowNext));
        layouts.Saved["p1"] = NowNext;

        // Act
        var tab = RenderPage(context, "p1");

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout.page-style-newspaper #today-now-next-heading")));
        Assert.Contains("Mornings", tab.Markup);
        Assert.DoesNotContain(">Page<", tab.Markup);
    }

    [Fact]
    public async Task ACustomPageUpdatesItsTitleAndStyleWhenPageSettingsChange()
    {
        // Arrange
        var (context, layouts, changes, _) = EditorContext();
        await using var _ = context;
        var pages = AddPages(context, new CustomPage("p1", "Mornings", "clock", "newspaper", 0, false, NowNext));
        layouts.Saved["p1"] = NowNext;
        var tab = RenderPage(context, "p1");
        tab.WaitForElement(".page-layout.page-style-newspaper");
        pages.Pages[0] = pages.Pages[0] with { Title = "Evenings", LayoutStyleId = "focus" };

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, IUserPages.Changed));

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout.page-style-focus")));
        Assert.Contains("Evenings", tab.Markup);
    }

    [Fact]
    public async Task ABlankCustomPageShowsTheEmptyState()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context, new CustomPage("p1", "Blank", "page", "grid", 0, false, PageLayout.Empty));

        // Act
        var tab = RenderPage(context, "p1");

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("This page is empty.", tab.Find("[data-state=custom-page-empty]").TextContent));
        Assert.Empty(tab.FindAll(".page-layout"));
    }

    [Fact]
    public async Task AnEmptyCustomPagesEditActionOpensTheEditor()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context, new CustomPage("p1", "Blank", "page", "grid", 0, false, PageLayout.Empty));
        var tab = RenderPage(context, "p1");
        var edit = tab.WaitForElement("[data-state=custom-page-empty] button");

        // Act
        await edit.ClickAsync(new());

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".layout-editor")));
    }

    [Fact]
    public async Task SavingTheFirstBlockOnAnEmptyCustomPageRendersTheBlock()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context, new CustomPage("p1", "Blank", "page", "grid", 0, false, PageLayout.Empty));
        var tab = RenderPage(context, "p1");
        await tab.WaitForElement("[data-state=custom-page-empty] button").ClickAsync(new());
        tab.WaitForElement(".layout-editor");
        await Button(tab, "Add row").ClickAsync(new());
        await tab.Find("#layout-editor-add-0-0").ChangeAsync(new() { Value = "today-now-next" });
        await Button(tab, "Add the chosen block to row 1, column 1").ClickAsync(new());

        // Act
        await Button(tab, "Save layout").ClickAsync(new());

        // Assert
        Assert.Equal(("p1", (PageLayout?)NowNext), Assert.Single(layouts.Writes));
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout.page-style-grid #today-now-next-heading")));
    }

    [Fact]
    public async Task AnotherOwnersOrMissingPageShowsThatItDoesntExistWithoutLayoutCommands()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context);
        layouts.Saved["p2"] = NowNext;

        // Act
        var tab = RenderPage(context, "p2");

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("doesn't exist", tab.Find("[data-state=custom-page-missing]").TextContent));
        Assert.Empty(tab.FindAll(".page-layout"));
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Contains("Edit layout"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACustomPageShowsTheEmptyStateOnlyWhenItsLastBlockIsUnavailable(bool empty)
    {
        // Arrange
        var (context, layouts, changes, _) = EditorContext();
        await using var _ = context;
        var source = new PresenceSource { Empty = !empty };
        context.Services.AddSingleton(source).AddPaneView<PresenceTestPaneView>();
        var layout = new PageLayout([new PageRow([new PageColumn([PresenceTestPaneView.BlockId])])]);
        AddPages(context, new CustomPage("p1", "Weather", "page", "grid", 0, false, layout));
        layouts.Saved["p1"] = layout;

        var tab = RenderPage(context, "p1");
        tab.WaitForElement(empty ? ".page-layout:not([hidden]) .presence-test" : "[data-state=custom-page-empty]");
        source.Empty = empty;

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, PresenceSource.Topic));

        // Assert
        if (empty)
        {
            tab.WaitForAssertion(() => Assert.Contains("Nothing on this page is available",
                tab.Find("[data-state=custom-page-empty]").TextContent));
            Assert.Equal("Edit", tab.Find("[data-state=custom-page-empty] button").TextContent.Trim());
            Assert.True(tab.Find(".page-layout").HasAttribute("hidden"));
        }
        else
        {
            tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout:not([hidden]) .presence-test")));
            Assert.Empty(tab.FindAll("[data-state=custom-page-empty]"));
        }
    }

    private sealed class PresenceSource
    {
        public static readonly TayOs.Models.ChangeTopic Topic = new("test.presence");
        public bool Empty { get; set; }
    }

    // Like Weather's Today card without a saved place, it renders nothing once it knows there's nothing to show.
    private sealed class PresenceTestPaneView : ControlPaneView<PresenceTestPane>, IPaneView
    {
        public const string BlockId = "presence-test";
        public override string Id => "presence";
        public override string Title => "Presence";
        public override string Icon => "○";
        public IEnumerable<PaneControl> TodayControls => [PaneControl.For<PresenceTestCard>(BlockId, PaneRegion.Side)];
    }

    private sealed class PresenceTestPane : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls() => [];
    }

    private sealed class PresenceTestCard : PaneControlComponent
    {
        [Inject] private PresenceSource Source { get; set; } = default!;

        protected override bool RendersNothing => Source.Empty;

        protected override void OnInitialized() => Watch(PresenceSource.Topic, () => Task.CompletedTask);

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            if (RendersNothing)
                return;
            builder.OpenElement(0, "p");
            builder.AddAttribute(1, "class", "presence-test");
            builder.AddContent(2, "Here");
            builder.CloseElement();
        }
    }

    [Fact]
    public async Task APageFromTheTodayTemplateRendersTodayWithThePagesTitleStyleAndLayout()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context, new CustomPage("t2", "Work day", "star", "focus", 0, false, PageLayout.Empty) { TemplateId = "today" });
        layouts.Saved["t2"] = NowNext;
        context.Services.AddCascadingValue(_ => new PaneNavigation(CustomPagePaneView.Destination("t2"), default));

        // Act
        var tab = context.Render<TodayTab>(parameters => parameters.Add(p => p.Title, "Today").Add(p => p.Context, OwnerContext()));

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout.page-style-focus #today-now-next-heading")));
        Assert.Contains("Work day", tab.Find("h1, h2").TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletedStarterPageSaysSoAtItsOwnRoute(bool newspaper)
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context);
        layouts.Saved[newspaper ? "newspaper" : "today"] = NowNext;

        // Act
        IRenderedComponent<IComponent> tab = newspaper
            ? context.Render<NewspaperTab>(parameters => parameters.Add(p => p.Title, "Newspaper").Add(p => p.Context, OwnerContext()))
            : context.Render<TodayTab>(parameters => parameters.Add(p => p.Title, "Today").Add(p => p.Context, OwnerContext()));

        // Assert
        tab.WaitForAssertion(() => Assert.Contains($"You deleted your {(newspaper ? "Newspaper" : "Today")} page.",
            tab.Find("[data-state=page-deleted]").TextContent));
        Assert.Empty(tab.FindAll(".page-layout"));
        Assert.Contains("Open Pages", tab.Find("[data-state=page-deleted] button").TextContent);
    }

    [Theory]
    [InlineData("grid")]
    [InlineData("focus")]
    public async Task AnUncustomizedTodayPageUsesTheDefaultLayoutInItsStyle(string style)
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context, new CustomPage("today", "Today", "clock", style, 0, false, PageLayout.Empty) { TemplateId = "today" });

        // Act
        var tab = context.Render<TodayTab>(parameters => parameters.Add(p => p.Title, "Today").Add(p => p.Context, OwnerContext()));

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll($".page-layout.page-style-{style} #today-agenda-heading")));
    }

    [Theory]
    [InlineData("newspaper", true)]
    [InlineData("grid", false)]
    public async Task ANewspaperPageMountsTheEditorialStylesheetOnlyInTheNewspaperStyle(string style, bool editorial)
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context, new CustomPage("newspaper", "Newspaper", "paper", style, 0, false, PageLayout.Empty) { TemplateId = "newspaper" });
        AddPaper(context).Edition = Edition(Now, lead: null);

        // Act
        var tab = context.Render<NewspaperTab>(parameters => parameters.Add(p => p.Title, "Newspaper").Add(p => p.Context, OwnerContext()));

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll($".page-layout.page-style-{style}")));
        Assert.Equal(editorial, tab.FindAll("style.newspaper-style").Count == 1);
    }

    [Fact]
    public async Task ATemplatePageShowsLoadingWhileItsPageReadIsPending()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        AddGatedTemplatePage(context);

        // Act
        var tab = RenderPage(context, "c1");

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll("[data-state=custom-page-loading]")));
    }

    [Fact]
    public async Task ATemplatesCardsLoadWhenThePageArrivesAfterItsLayout()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        var gate = AddGatedTemplatePage(context);
        var tab = RenderPage(context, "c1");
        tab.WaitForElement("[data-state=custom-page-loading]");

        // Act
        await tab.InvokeAsync(() => gate.SetResult());

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("Contributed content", tab.Find(".page-layout").TextContent));
    }

    private static TaskCompletionSource AddGatedTemplatePage(BunitContext context)
    {
        context.Services.AddSingleton<IPageBlock>(new TestPageBlock("generic-card", Card.Create().Text("Contributed content").Build()));
        var template = new PageTemplate("cards", "Cards", "grid", "grid")
        {
            Layout = new([new PageRow([new PageColumn(["generic-card"])])])
        };
        var pages = AddPages(context, new CustomPage("c1", "Cards", "grid", "grid", 0, false, PageLayout.Empty) { TemplateId = "cards" });
        pages.Templates = [template];
        return pages.Gate = new();
    }

    private static FakePages AddPages(BunitContext context, params CustomPage[] pages)
    {
        var fake = new FakePages([.. pages]);
        context.Services.AddSingleton<IUserPages>(fake);
        return fake;
    }

    private static IRenderedComponent<CustomPageTab> RenderPage(BunitContext context, string pageId)
    {
        context.Services.AddCascadingValue(_ => new PaneNavigation(CustomPagePaneView.Destination(pageId), default));
        return context.Render<CustomPageTab>(parameters => parameters.Add(p => p.Title, "Page").Add(p => p.Context, OwnerContext()));
    }

    // The owner's own pages; another owner's page isn't in its list.
    private sealed class FakePages(List<CustomPage> pages) : IUserPages
    {
        public List<CustomPage> Pages => pages;
        public Task<IReadOnlyList<CustomPage>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<CustomPage>>([.. pages]);
        public TaskCompletionSource? Gate { get; set; }
        public async Task<CustomPage?> GetAsync(string pageId, CancellationToken ct)
        {
            if (Gate is { } gate)
                await gate.Task;
            return pages.FirstOrDefault(page => page.Id == pageId);
        }
        public Task<CustomPage> CreateAsync(string title, string iconId, string layoutStyleId, PageLayout layout, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task UpdateAsync(string pageId, string title, string iconId, string layoutStyleId, int order, bool isHidden, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteAsync(string pageId, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<PageTemplate> Templates { get; set; } = [];
        public Task<CustomPage> CreateFromTemplateAsync(string templateId, string title, string iconId, string layoutStyleId,
            CancellationToken ct) => throw new NotSupportedException();
        public Task ResetAsync(string pageId, CancellationToken ct) => throw new NotSupportedException();
    }
}
