using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Pages;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Today;

[Trait("Category", "Unit")]
public sealed class CustomPagesSettingsTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly PageTemplate Starter = new("today", "Today", "clock", "grid") { IsStarter = true };

    [Fact]
    public async Task TheListShowsEachPagesIconTitleAndBadgeWithTheCountAndNoMetadata()
    {
        // Arrange
        var pages = new PagesFake(Page("h", "Hidden", hidden: true), Page("a", "Alpha") with { IconId = "clock" },
            Page("today", "Mine") with { TemplateId = "today" }) { Templates = [Starter] };
        await using var context = CreateContext(pages);

        // Act
        var harness = Harness.Render(context, PagesPaneView.Destination);

        // Assert
        var list = harness.Tab.Find("[aria-labelledby=pages-list-title]");
        Assert.Contains("3 of 20", harness.Tab.Find(".pages-list__count").TextContent);
        Assert.Equal("./pages/new", harness.Tab.Find(".pages-list__new").GetAttribute("href"));
        var rows = harness.Tab.FindAll(".pages-list__rows > li");
        Assert.Equal(["Hidden", "Alpha", "Mine"], rows.Select(row => row.QuerySelector(".pages-row__title")!.TextContent));
        Assert.Equal(["./pages/h", "./pages/a", "./pages/today"], rows.Select(row => row.QuerySelector("a")!.GetAttribute("href")));
        Assert.Equal("◷", rows[1].QuerySelector(".pages-row__icon")!.TextContent);
        Assert.Contains("Hidden", rows[0].QuerySelector(".status-chip")!.TextContent);
        Assert.Contains("Landing page", rows[1].QuerySelector(".status-chip")!.TextContent);
        Assert.Null(rows[2].QuerySelector(".status-chip"));
        Assert.DoesNotContain("style", list.TextContent);
        Assert.DoesNotContain("template", list.TextContent);
        Assert.Equal(0, harness.Tab.Shell().DetailRequest);
        Assert.Empty(harness.Tab.RegionControlIds(PaneRegion.Detail));
    }

    [Fact]
    public async Task NewPageIsUnavailableAtTheCapAndExplainsWhy()
    {
        // Arrange
        var pages = new PagesFake([.. Enumerable.Range(0, IUserPages.MaxPages).Select(i => Page($"p{i}", $"Page {i}"))]);
        await using var context = CreateContext(pages);

        // Act
        var harness = Harness.Render(context, PagesPaneView.NewPage);

        // Assert
        var link = harness.Tab.Find(".pages-list__new");
        Assert.Null(link.GetAttribute("href"));
        Assert.Equal("true", link.GetAttribute("aria-disabled"));
        Assert.Contains("the most you can keep", harness.Tab.Find($"#{link.GetAttribute("aria-describedby")}").TextContent);
        Assert.Contains("the most you can keep", harness.Tab.Find("[data-state=pages-limit]").TextContent);
        Assert.Empty(harness.Tab.FindAll("form"));
    }

    [Fact]
    public async Task SelectingAPageOpensItsSettingsBesideTheList()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"), Page("today", "Mine") with { TemplateId = "today", IconId = "clock" })
        {
            Templates = [Starter],
        };
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Destination);

        // Act
        harness.Go(PagesPaneView.Page("today"));

        // Assert
        var shell = harness.Tab.Shell();
        Assert.Equal("Mine", shell.DetailLabel);
        Assert.True(shell.DetailRequest > 0);
        Assert.Equal(PaneRegion.Main, harness.Tab.RegionOf("pages-list"));
        Assert.Equal(["pages-detail-header", "pages-form", "pages-visibility", "pages-danger"],
            harness.Tab.RegionControlIds(PaneRegion.Detail));
        Assert.Equal("page", harness.Tab.Find(".pages-row[href='./pages/today']").GetAttribute("aria-current"));
        Assert.Equal("Mine", harness.Tab.Find(".custom-page-head h3").TextContent);
        Assert.Contains("From the Today template", harness.Tab.Find(".custom-page-head").TextContent);
        Assert.Equal("./p/today", harness.Tab.Find("[aria-label='Open Mine']").GetAttribute("href"));
        Assert.Equal("Mine", harness.Tab.Find("#pages-form-name").GetAttribute("value"));
        Assert.True(harness.Tab.Find("input[type=radio][value=clock]").HasAttribute("checked"));
        Assert.Equal("Save", harness.Tab.Find("form button[type=submit]").TextContent);
        Assert.Empty(harness.Tab.FindAll("#pages-form-template"));
        Assert.True(harness.Tab.Find("[aria-label='Show Mine in the menu']").HasAttribute("checked"));
        var danger = harness.Tab.Find(".custom-page-danger");
        Assert.Equal(["Reset to default", "Delete"], danger.QuerySelectorAll("button").Select(button => button.TextContent));
    }

    [Fact]
    public async Task TheIconPickerIsAGridOfNamedGlyphTiles()
    {
        // Arrange
        await using var context = CreateContext(new PagesFake(Page("a", "Alpha")));

        // Act
        var harness = Harness.Render(context, PagesPaneView.Page("a"));

        // Assert
        var tiles = harness.Tab.FindAll(".custom-page-form__icon-grid .custom-page-form__icon");
        Assert.Equal(PageIcons.All.Select(icon => icon.DisplayName), tiles.Select(tile => tile.GetAttribute("title")));
        Assert.Equal(PageIcons.All.Select(icon => icon.DisplayName),
            tiles.Select(tile => tile.QuerySelector("input[type=radio]")!.GetAttribute("aria-label")));
        Assert.Equal(PageIcons.All.Select(icon => icon.Glyph), tiles.Select(tile => tile.TextContent.Trim()));
    }

    [Fact]
    public async Task NewPageCreatesABlankPageThenSelectsItAndOffersOpenPage()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"));
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.NewPage);
        await harness.Tab.Find("form").SubmitAsync();
        Assert.Contains("Enter a page title of 1 to 120 characters.", harness.Tab.Find("[role=alert]").TextContent);
        await harness.Tab.Find("#pages-form-name").InputAsync("  Mornings ");
        await harness.Tab.Find("input[type=radio][value=clock]").ChangeAsync(new());
        await harness.Tab.Find("#pages-form-style").ChangeAsync(new() { Value = "newspaper" });

        // Act
        await harness.Tab.Find("form").SubmitAsync();
        harness.Follow();

        // Assert
        var page = pages.Pages[1];
        Assert.Equal(("Mornings", "clock", "newspaper", false, PageLayout.Empty),
            (page.Title, page.IconId, page.LayoutStyleId, page.IsHidden, page.Layout));
        Assert.Equal(PagesPaneView.Page(page.Id), harness.Requested.Last());
        Assert.Equal(PaneRegion.Detail, harness.Tab.RegionOf("pages-notice"));
        Assert.Contains("Created Mornings. Open it to add blocks.", harness.Tab.Find("[data-state=pages-notice]").TextContent);
        Assert.Equal($"./p/{page.Id}", harness.Tab.Find("[data-state=pages-notice] a").GetAttribute("href"));
        Assert.Equal("Mornings", harness.Tab.Find(".custom-page-head h3").TextContent);
        Assert.Contains("2 of 20", harness.Tab.Find(".pages-list__count").TextContent);
    }

    [Fact]
    public async Task NewPageCanStartFromATemplateWhichFillsInItsTitleIconAndStyle()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha")) { Templates = [Starter] };
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.NewPage);
        Assert.Equal(["", "today"], harness.Tab.FindAll("#pages-form-template option").Select(option => option.GetAttribute("value")));

        // Act
        await harness.Tab.Find("#pages-form-template").ChangeAsync(new() { Value = "today" });

        // Assert
        Assert.Equal("Today", harness.Tab.Find("#pages-form-name").GetAttribute("value"));
        Assert.True(harness.Tab.Find("input[type=radio][value=clock]").HasAttribute("checked"));
        Assert.Equal("grid", harness.Tab.Find("#pages-form-style").GetAttribute("value"));
    }

    [Fact]
    public async Task CancellingTheNewPageFormReturnsToTheList()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"));
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.NewPage);

        // Act
        await Button(harness.Tab, "Cancel").ClickAsync(new());

        // Assert
        Assert.Equal(PagesPaneView.Destination, harness.Requested.Single());
        Assert.Single(pages.Pages);
    }

    [Fact]
    public async Task SavingKeepsAMoveOrHideMadeWhileTheFormWasOpen()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"), Page("b", "Beta"));
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Page("a"));
        await harness.Tab.Find("#pages-form-name").InputAsync("Mornings");
        await harness.Tab.Find("#pages-form-style").ChangeAsync(new() { Value = "focus" });
        await Label(harness.Tab, "Move Alpha down").ClickAsync(new());
        await Label(harness.Tab, "Show Alpha in the menu").ChangeAsync(new());

        // Act
        await harness.Tab.Find("form").SubmitAsync();

        // Assert
        Assert.Equal(["b", "a"], pages.Pages.Select(page => page.Id));
        Assert.Equal(("Mornings", "focus", true), (pages.Pages[1].Title, pages.Pages[1].LayoutStyleId, pages.Pages[1].IsHidden));
        Assert.Equal(PaneRegion.Detail, harness.Tab.RegionOf("pages-notice"));
        Assert.Contains("Saved Mornings.", harness.Tab.Find("[data-state=pages-notice]").TextContent);
        Assert.Equal("Mornings", harness.Tab.Find(".custom-page-head h3").TextContent);
    }

    [Fact]
    public async Task MovingAPageReordersItAndKeepsFocusOnTheMovedRow()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"), Page("b", "Beta"), Page("c", "Gamma"));
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Destination);
        Assert.True(Label(harness.Tab, "Move Alpha up").HasAttribute("disabled"));
        Assert.True(Label(harness.Tab, "Move Gamma down").HasAttribute("disabled"));

        // Act
        await Label(harness.Tab, "Move Alpha down").ClickAsync(new());

        // Assert
        Assert.Equal(["b", "a", "c"], pages.Pages.Select(page => page.Id));
        Assert.Contains("Moved Alpha to position 2.", harness.Tab.Find("[data-state=pages-notice]").TextContent);
        Assert.Equal("Move up", Label(harness.Tab, "Move Alpha up").GetAttribute("title"));
        Assert.Equal("↓", Label(harness.Tab, "Move Alpha down").TextContent.Trim());
        context.JSInterop.VerifyFocusAsyncInvoke();
    }

    [Fact]
    public async Task ShowInMenuHidesThePageAndTheLastVisiblePageStaysInTheMenu()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"), Page("b", "Beta"));
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Page("b"));

        // Act
        await Label(harness.Tab, "Show Beta in the menu").ChangeAsync(new());
        harness.Go(PagesPaneView.Page("a"));

        // Assert
        Assert.True(pages.Pages[1].IsHidden);
        Assert.Contains("Hidden", harness.Tab.Find(".pages-row[href='./pages/b']").TextContent);
        var visibility = Label(harness.Tab, "Show Alpha in the menu");
        Assert.True(visibility.HasAttribute("disabled"));
        Assert.Contains("Keep at least one page visible", harness.Tab.Find($"#{visibility.GetAttribute("aria-describedby")}").TextContent);
        var delete = Label(harness.Tab, "Delete Alpha");
        Assert.True(delete.HasAttribute("disabled"));
        Assert.Contains("Keep at least one page visible", harness.Tab.Find($"#{delete.GetAttribute("aria-describedby")}").TextContent);
    }

    [Fact]
    public async Task CancellingADeleteConfirmationInTheDetailKeepsThePageAndItsDraft()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"), Page("b", "Beta"));
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Page("a"));
        await harness.Tab.Find("#pages-form-name").InputAsync("Mornings");
        await Label(harness.Tab, "Delete Alpha").ClickAsync(new());
        Assert.Contains("Delete Alpha?", Assert.Single(harness.Tab.FindAll("[data-state=pages-delete-confirm]")).TextContent);
        Assert.Single(harness.Tab.FindAll(".custom-page-danger [data-state=pages-delete-confirm]"));

        // Act
        await Button(harness.Tab, "Keep page").ClickAsync(new());

        // Assert
        Assert.Equal(2, pages.Pages.Count);
        Assert.Empty(harness.Tab.FindAll("[data-state=pages-delete-confirm]"));
        Assert.Equal("Mornings", harness.Tab.Find("#pages-form-name").GetAttribute("value"));
        Assert.Equal("Delete", Label(harness.Tab, "Delete Alpha").TextContent);
    }

    [Fact]
    public async Task DeletingTheLandingPagePromotesTheNextVisiblePageAndReturnsToTheList()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"), Page("h", "Hidden", hidden: true), Page("b", "Beta"));
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Page("a"));
        await Label(harness.Tab, "Delete Alpha").ClickAsync(new());

        // Act
        await Button(harness.Tab, "Delete page").ClickAsync(new());
        harness.Follow();

        // Assert
        Assert.Equal(["h", "b"], pages.Pages.Select(page => page.Id));
        Assert.Equal(PagesPaneView.Destination, harness.Requested.Last());
        Assert.Equal(PaneRegion.Top, harness.Tab.RegionOf("pages-notice"));
        Assert.Contains("Deleted Alpha.", harness.Tab.Find("[data-state=pages-notice]").TextContent);
        Assert.Contains("Landing page", harness.Tab.Find(".pages-row[href='./pages/b']").TextContent);
        Assert.Equal(0, harness.Tab.Shell().DetailRequest);
        Assert.Empty(harness.Tab.RegionControlIds(PaneRegion.Detail));
    }

    [Fact]
    public async Task ResetToDefaultRestoresATemplatePageAfterConfirmationInTheDetail()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"), Page("today", "Mine") with { TemplateId = "today" }) { Templates = [Starter] };
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Page("today"));
        await Label(harness.Tab, "Reset Mine to the Today default").ClickAsync(new());
        Assert.Contains("Reset Mine to the Today default?",
            harness.Tab.Find(".custom-page-danger [data-state=pages-reset-confirm]").TextContent);

        // Act
        await Button(harness.Tab, "Reset page").ClickAsync(new());

        // Assert
        Assert.Equal(["today"], pages.ResetPages);
        Assert.Equal(("Today", "clock"), (pages.Pages[1].Title, pages.Pages[1].IconId));
        Assert.Contains("Reset Mine to its default.", harness.Tab.Find("[data-state=pages-notice]").TextContent);
        Assert.Empty(harness.Tab.FindAll("[data-state=pages-reset-confirm]"));
        Assert.Equal("Today", harness.Tab.Find("#pages-form-name").GetAttribute("value"));
    }

    [Fact]
    public async Task AStoreRuleOrFailureIsReportedAndTheListReloads()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"), Page("b", "Beta"));
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Page("a"));
        // Another session hid Beta after this list loaded, so Alpha is now the last visible page.
        pages.Pages[1] = pages.Pages[1] with { IsHidden = true };
        await Label(harness.Tab, "Delete Alpha").ClickAsync(new());

        // Act
        await Button(harness.Tab, "Delete page").ClickAsync(new());

        // Assert
        Assert.Equal(PaneRegion.Detail, harness.Tab.RegionOf("pages-write-error"));
        Assert.Contains("Keep at least one page visible.", harness.Tab.Find("[data-state=pages-write-error]").TextContent);
        Assert.Equal(2, pages.Pages.Count);
        Assert.Empty(harness.Requested);
        Assert.True(Label(harness.Tab, "Delete Alpha").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AFailedWriteIsReported()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha"), Page("b", "Beta")) { Failure = new TimeoutException() };
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Destination);

        // Act
        await Label(harness.Tab, "Move Alpha down").ClickAsync(new());

        // Assert
        Assert.Contains("Couldn't update your pages. Try again.", harness.Tab.Find("[data-state=pages-write-error]").TextContent);
        Assert.Equal(["a", "b"], pages.Pages.Select(page => page.Id));
    }

    [Fact]
    public async Task AnUnknownPageExplainsAndLeadsBackToTheList()
    {
        // Arrange
        await using var context = CreateContext(new PagesFake(Page("a", "Alpha")));
        var harness = Harness.Render(context, PagesPaneView.Page("gone"));

        // Act
        await Button(harness.Tab, "Back to pages").ClickAsync(new());

        // Assert
        Assert.Contains("This page doesn't exist.", harness.Tab.Find("[data-state=pages-missing]").TextContent);
        Assert.Equal(PagesPaneView.Destination, harness.Requested.Single());
    }

    [Fact]
    public async Task OpeningAPageAsksForItsDetailWithABackAction()
    {
        // Arrange
        await using var context = CreateContext(new PagesFake(Page("a", "Alpha"), Page("b", "Beta")));
        var harness = Harness.Render(context, PagesPaneView.Destination);

        // Act
        harness.Go(PagesPaneView.Page("b"));

        // Assert
        Assert.Equal(1, harness.Tab.Shell().DetailRequest);
        Assert.Equal("Back to pages", harness.Tab.Shell().BackLabel);
    }

    [Fact]
    public async Task GoingBackFromAPageReturnsToTheList()
    {
        // Arrange
        await using var context = CreateContext(new PagesFake(Page("a", "Alpha"), Page("b", "Beta")));
        var harness = Harness.Render(context, PagesPaneView.Destination);
        harness.Go(PagesPaneView.Page("b"));
        await harness.Tab.GoBackAsync();

        // Act
        harness.Follow();

        // Assert
        Assert.Equal(PagesPaneView.Destination, harness.Requested.Single());
        Assert.Equal(0, harness.Tab.Shell().DetailRequest);
    }

    [Fact]
    public async Task AnUnavailableListIsReportedInTheOpenPage()
    {
        // Arrange
        await using var context = CreateContext(new PagesFake(Page("a", "Alpha")) { ListFailure = new TimeoutException() });

        // Act
        var harness = Harness.Render(context, PagesPaneView.Page("a"));

        // Assert
        Assert.Equal(1, harness.Tab.Shell().DetailRequest);
        Assert.Equal(PaneRegion.Detail, harness.Tab.RegionOf("pages-unavailable"));
        Assert.Contains("temporarily unavailable", harness.Tab.Find("[data-state=pages-unavailable]").TextContent);
    }

    [Fact]
    public async Task RetryingAnUnavailableListFromTheOpenPageKeepsThePageOpen()
    {
        // Arrange
        var pages = new PagesFake(Page("a", "Alpha")) { ListFailure = new TimeoutException() };
        await using var context = CreateContext(pages);
        var harness = Harness.Render(context, PagesPaneView.Page("a"));
        pages.ListFailure = null;

        // Act
        await Button(harness.Tab, "Try again").ClickAsync(new());

        // Assert
        Assert.True(harness.Tab.Shell().DetailRequest > 0);
        Assert.Equal(PaneRegion.Detail, harness.Tab.RegionOf("pages-detail-header"));
        Assert.Equal("Alpha", harness.Tab.Find(".custom-page-head h3").TextContent);
    }

    [Theory]
    [InlineData("pages", null, null)]
    [InlineData("pages/new", "new", null)]
    [InlineData("pages/a1b2", null, "a1b2")]
    [InlineData("settings/pages", null, null)]
    public void PagesLinksRoundTripAndTheOldSettingsLinkOpensTheList(string path, string? section, string? pageId)
    {
        // Arrange
        var routes = new PaneRoutes([new PagesPaneView(), new CustomPagePaneView()]);

        // Act
        var destination = routes.Match(path);

        // Assert
        Assert.Equal(new PaneDestination(PagesPaneView.PaneId, section, ItemId: pageId), destination);
        Assert.Equal("./" + (path == "settings/pages" ? "pages" : path), routes.Href(destination!));
    }

    private static CustomPage Page(string id, string title, bool hidden = false) =>
        new(id, title, "page", "grid", 0, hidden, PageLayout.Empty);

    private static IElement Button(IRenderedComponent<IComponent> tab, string text) =>
        tab.FindAll("button, a").Single(button => button.TextContent.Trim() == text);

    private static IElement Label(IRenderedComponent<IComponent> tab, string label) =>
        tab.Find($"[aria-label=\"{label}\"]");

    // Renders Pages at a destination and records where it navigates; Follow applies the latest navigation, as the dashboard does.
    private sealed class Harness
    {
        private static readonly PaneViewContext PaneContext = new([], null, default, default);
        private IRenderedComponent<CascadingValue<PaneNavigation>> _host = default!;
        private EventCallback<PaneDestination> _navigate;

        public List<PaneDestination> Requested { get; } = [];
        public IRenderedComponent<IComponent> Tab => _host;

        public static Harness Render(BunitContext context, PaneDestination destination)
        {
            var harness = new Harness();
            harness._navigate = EventCallback.Factory.Create<PaneDestination>(new object(), harness.Requested.Add);
            harness._host = context.Render<CascadingValue<PaneNavigation>>(parameters => harness.At(parameters, destination));
            return harness;
        }

        public void Go(PaneDestination destination) => _host.Render(parameters => At(parameters, destination));

        private void At(ComponentParameterCollectionBuilder<CascadingValue<PaneNavigation>> parameters, PaneDestination destination) =>
            parameters.Add(cascade => cascade.Value, new(destination, _navigate))
                .AddChildContent<CustomPagesSettingsTab>(tab => tab
                    .Add(component => component.Title, "Pages")
                    .Add(component => component.Context, PaneContext));

        public void Follow() => Go(Requested.Last());
    }

    private static BunitContext CreateContext(PagesFake pages)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        context.Services.AddLogging().AddSingleton<IUserPages>(pages).AddSingleton(failures)
            .AddSingleton(new PaneRoutes([new PagesPaneView(), new CustomPagePaneView()]))
            .AddSingleton<IOwnerChanges>(new FakeOwnerChanges(OwnerId));
        context.AddCurrentUser(OwnerId);
        return context;
    }

    // Applies the store's rules: the page cap, valid details and keeping one page visible.
    private sealed class PagesFake(params CustomPage[] pages) : IUserPages
    {
        private int _next;

        public List<CustomPage> Pages { get; } = [.. pages];
        public Exception? Failure { get; set; }

        public Exception? ListFailure { get; set; }

        public Task<IReadOnlyList<CustomPage>> ListAsync(CancellationToken ct) => ListFailure is { } failure
            ? Task.FromException<IReadOnlyList<CustomPage>>(failure)
            : Task.FromResult<IReadOnlyList<CustomPage>>([.. Pages.Select((page, i) => page with { Order = i })]);

        public Task<CustomPage?> GetAsync(string pageId, CancellationToken ct) => Task.FromResult(Pages.FirstOrDefault(page => page.Id == pageId));

        public Task<CustomPage> CreateAsync(string title, string iconId, string layoutStyleId, PageLayout layout, CancellationToken ct)
        {
            Fail();
            if (Pages.Count >= IUserPages.MaxPages)
                throw new InvalidOperationException("Too many pages.");
            Validate(title, iconId, layoutStyleId);
            var page = new CustomPage($"new{++_next}", title.Trim(), iconId, layoutStyleId, Pages.Count, false, layout);
            Pages.Add(page);
            return Task.FromResult(page);
        }

        public Task UpdateAsync(string pageId, string title, string iconId, string layoutStyleId, int order, bool isHidden, CancellationToken ct)
        {
            Fail();
            Validate(title, iconId, layoutStyleId);
            var index = Pages.FindIndex(page => page.Id == pageId);
            if (index < 0)
                throw new KeyNotFoundException();
            if (order < 0 || order >= Pages.Count)
                throw new ArgumentOutOfRangeException(nameof(order));
            var page = Pages[index];
            if (isHidden)
                RequireAnotherVisible(page);
            Pages.RemoveAt(index);
            Pages.Insert(order, page with { Title = title.Trim(), IconId = iconId, LayoutStyleId = layoutStyleId, IsHidden = isHidden });
            return Task.CompletedTask;
        }

        public IReadOnlyList<PageTemplate> Templates { get; init; } = [];

        public Task<CustomPage> CreateFromTemplateAsync(string templateId, string title, string iconId, string layoutStyleId,
            CancellationToken ct)
        {
            var template = Templates.FirstOrDefault(template => template.Id == templateId) ?? throw new ArgumentException("No template.");
            var page = CreateAsync(title, iconId, layoutStyleId, PageLayout.Empty, ct).Result with { TemplateId = template.Id };
            Pages[^1] = page;
            return Task.FromResult(page);
        }

        public Task ResetAsync(string pageId, CancellationToken ct)
        {
            Fail();
            var index = Pages.FindIndex(page => page.Id == pageId);
            if (index < 0)
                throw new KeyNotFoundException();
            var template = Templates.FirstOrDefault(template => template.Id == Pages[index].TemplateId)
                ?? throw new InvalidOperationException("No template.");
            ResetPages.Add(pageId);
            Pages[index] = Pages[index] with { Title = template.Title, IconId = template.IconId, LayoutStyleId = template.LayoutStyleId };
            return Task.CompletedTask;
        }

        public List<string> ResetPages { get; } = [];

        public Task DeleteAsync(string pageId, CancellationToken ct)
        {
            Fail();
            if (Pages.FirstOrDefault(page => page.Id == pageId) is { } page)
            {
                RequireAnotherVisible(page);
                Pages.Remove(page);
            }
            return Task.CompletedTask;
        }

        private void Fail()
        {
            if (Failure is { } failure)
                throw failure;
        }

        private void RequireAnotherVisible(CustomPage page)
        {
            if (!page.IsHidden && !Pages.Any(other => other.Id != page.Id && !other.IsHidden))
                throw new InvalidOperationException("Keep at least one page visible.");
        }

        private static void Validate(string title, string iconId, string styleId)
        {
            if (string.IsNullOrWhiteSpace(title) || PageIcons.Find(iconId) is null || PageLayoutStyles.Find(styleId) is null)
                throw new ArgumentException("Invalid page details.", nameof(title));
        }
    }
}
