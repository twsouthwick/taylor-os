using Bunit;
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

    [Fact]
    public async Task NewPageCreatesABlankPageWithTheChosenTitleIconAndStyle()
    {
        var pages = new PagesFake();
        await using var context = CreateContext(pages);
        var tab = context.Render<CustomPagesSettingsTab>();
        Assert.Contains("You don't have any pages yet.", tab.Find("[data-state=pages-empty]").TextContent);

        await Button(tab, "New page").ClickAsync(new());
        await tab.Find("form").SubmitAsync();
        Assert.Contains("Enter a page title of 1 to 120 characters.", tab.Find("[role=alert]").TextContent);
        Assert.Empty(pages.Pages);

        await tab.Find("#pages-form-name").InputAsync("  Mornings ");
        await tab.Find("input[type=radio][value=clock]").ChangeAsync(new());
        await tab.Find("#pages-form-style").ChangeAsync(new() { Value = "newspaper" });
        await tab.Find("form").SubmitAsync();

        var page = Assert.Single(pages.Pages);
        Assert.Equal(("Mornings", "clock", "newspaper", false, PageLayout.Empty),
            (page.Title, page.IconId, page.LayoutStyleId, page.IsHidden, page.Layout));
        Assert.Contains("Created Mornings. Open it to add blocks.", tab.Find("[data-state=pages-notice]").TextContent);
        Assert.Equal($"./p/{page.Id}", tab.Find("[data-state=pages-notice] a").GetAttribute("href"));
        Assert.Empty(tab.FindAll("form"));
        Assert.Contains("Your pages (1 of 20)", tab.Markup);
        Assert.Contains("◷ Mornings", tab.Find("[aria-labelledby=pages-list-title]").TextContent);
        Assert.Contains("Landing page", tab.Find("[aria-labelledby=pages-list-title]").TextContent);
    }

    [Fact]
    public async Task NewPageCanStartFromATemplateWhichFillsInItsTitleIconAndStyle()
    {
        var pages = new PagesFake(Page("a", "Alpha")) { Templates = [Starter] };
        await using var context = CreateContext(pages);
        var tab = context.Render<CustomPagesSettingsTab>();

        await Button(tab, "New page").ClickAsync(new());
        Assert.Equal(["", "today"], tab.FindAll("#pages-form-template option").Select(option => option.GetAttribute("value")));
        await tab.Find("#pages-form-template").ChangeAsync(new() { Value = "today" });
        Assert.Equal("Today", tab.Find("#pages-form-name").GetAttribute("value"));
        Assert.True(tab.Find("input[type=radio][value=clock]").HasAttribute("checked"));
        await tab.Find("#pages-form-name").InputAsync("Work day");
        await tab.Find("form").SubmitAsync();

        var page = pages.Pages[1];
        Assert.Equal(("Work day", "clock", "grid", "today"), (page.Title, page.IconId, page.LayoutStyleId, page.TemplateId));
        Assert.Contains("Created Work day.", tab.Find("[data-state=pages-notice]").TextContent);
        Assert.Contains("From the Today template", tab.Find("[aria-labelledby=pages-list-title]").TextContent);

        // Editing a page doesn't offer templates.
        await Label(tab, "Edit Alpha's title, icon and style").ClickAsync(new());
        Assert.Empty(tab.FindAll("#pages-form-template"));
    }

    [Fact]
    public async Task ResetToDefaultRestoresATemplatePageAfterConfirmation()
    {
        var pages = new PagesFake(Page("a", "Alpha"), Page("today", "Mine") with { TemplateId = "today" }) { Templates = [Starter] };
        await using var context = CreateContext(pages);
        var tab = context.Render<CustomPagesSettingsTab>();
        Assert.Empty(tab.FindAll("[aria-label='Reset Alpha to the Today default']"));

        await Label(tab, "Reset Mine to the Today default").ClickAsync(new());
        Assert.Contains("Reset Mine to the Today default?", tab.Find("[data-state=pages-reset-confirm]").TextContent);
        await Button(tab, "Keep changes").ClickAsync(new());
        Assert.Empty(pages.ResetPages);

        await Label(tab, "Reset Mine to the Today default").ClickAsync(new());
        await Button(tab, "Reset page").ClickAsync(new());
        Assert.Equal(["today"], pages.ResetPages);
        Assert.Equal(("Today", "clock"), (pages.Pages[1].Title, pages.Pages[1].IconId));
        Assert.Contains("Reset Mine to its default.", tab.Find("[data-state=pages-notice]").TextContent);
        Assert.Empty(tab.FindAll("[data-state=pages-reset-confirm]"));
    }

    private static readonly PageTemplate Starter = new("today", "Today", "clock", "grid") { IsStarter = true };

    [Fact]
    public async Task EditingReorderingAndHidingUpdateThePageAndKeepOnePageVisible()
    {
        var pages = new PagesFake(Page("a", "Alpha"), Page("b", "Beta"));
        await using var context = CreateContext(pages);
        var tab = context.Render<CustomPagesSettingsTab>();

        await Label(tab, "Edit Alpha's title, icon and style").ClickAsync(new());
        Assert.Equal("Alpha", tab.Find("#pages-form-name").GetAttribute("value"));
        await tab.Find("#pages-form-name").InputAsync("Mornings");
        await tab.Find("#pages-form-style").ChangeAsync(new() { Value = "focus" });
        await tab.Find("form").SubmitAsync();
        Assert.Equal(("Mornings", "focus"), (pages.Pages[0].Title, pages.Pages[0].LayoutStyleId));

        Assert.True(Label(tab, "Move Mornings up").HasAttribute("disabled"));
        await Label(tab, "Move Mornings down").ClickAsync(new());
        Assert.Equal(["b", "a"], pages.Pages.Select(page => page.Id));
        Assert.Contains("Moved Mornings to position 2.", tab.Find("[data-state=pages-notice]").TextContent);

        await Label(tab, "Hide Beta from the menu").ClickAsync(new());
        Assert.True(pages.Pages[0].IsHidden);
        Assert.Contains("Its link still works.", tab.Find("[data-state=pages-notice]").TextContent);
        // Mornings is now the only visible page and the landing page.
        Assert.True(Label(tab, "Hide Mornings (keep at least one page visible)").HasAttribute("disabled"));
        Assert.True(Label(tab, "Delete Mornings (keep at least one page visible)").HasAttribute("disabled"));
        var rows = tab.FindAll("[aria-labelledby=pages-list-title] li");
        Assert.Contains("Hidden", rows[0].TextContent);
        Assert.Contains("Landing page", rows[1].TextContent);

        await Label(tab, "Show Beta in the menu").ClickAsync(new());
        Assert.False(pages.Pages[0].IsHidden);
    }

    [Fact]
    public async Task SavingAnEditKeepsAMoveOrHideMadeWhileTheFormWasOpen()
    {
        var pages = new PagesFake(Page("a", "Alpha"), Page("b", "Beta"));
        await using var context = CreateContext(pages);
        var tab = context.Render<CustomPagesSettingsTab>();

        await Label(tab, "Edit Alpha's title, icon and style").ClickAsync(new());
        await tab.Find("#pages-form-name").InputAsync("Mornings");
        await Label(tab, "Move Alpha down").ClickAsync(new());
        await Label(tab, "Hide Alpha from the menu").ClickAsync(new());
        Assert.Equal("Mornings", tab.Find("#pages-form-name").GetAttribute("value"));
        await tab.Find("form").SubmitAsync();

        Assert.Equal(["b", "a"], pages.Pages.Select(page => page.Id));
        Assert.Equal(("Mornings", true), (pages.Pages[1].Title, pages.Pages[1].IsHidden));
    }

    [Fact]
    public async Task DeletingTheLandingPageAsksFirstAndTheNextVisiblePageBecomesTheLandingPage()
    {
        var pages = new PagesFake(Page("a", "Alpha"), Page("h", "Hidden", hidden: true), Page("b", "Beta"));
        await using var context = CreateContext(pages);
        var tab = context.Render<CustomPagesSettingsTab>();

        await Label(tab, "Delete Alpha").ClickAsync(new());
        Assert.Contains("Delete Alpha?", tab.Find("[data-state=pages-delete-confirm]").TextContent);
        await Button(tab, "Keep page").ClickAsync(new());
        Assert.Equal(3, pages.Pages.Count);

        await Label(tab, "Delete Alpha").ClickAsync(new());
        await Button(tab, "Delete page").ClickAsync(new());

        Assert.Equal(["h", "b"], pages.Pages.Select(page => page.Id));
        Assert.Contains("Deleted Alpha.", tab.Find("[data-state=pages-notice]").TextContent);
        var rows = tab.FindAll("[aria-labelledby=pages-list-title] li");
        Assert.Contains("Landing page", rows[1].TextContent);
        Assert.True(Label(tab, "Delete Beta (keep at least one page visible)").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AStoreRuleOrFailureIsReportedAndTheListReloads()
    {
        var pages = new PagesFake(Page("a", "Alpha"), Page("b", "Beta"));
        await using var context = CreateContext(pages);
        var tab = context.Render<CustomPagesSettingsTab>();

        // Another session hid Beta after this list loaded, so Alpha is now the last visible page.
        pages.Pages[1] = pages.Pages[1] with { IsHidden = true };
        await Label(tab, "Delete Alpha").ClickAsync(new());
        await Button(tab, "Delete page").ClickAsync(new());
        Assert.Contains("Keep at least one page visible.", tab.Find("[data-state=pages-write-error]").TextContent);
        Assert.Equal(2, pages.Pages.Count);
        Assert.True(Label(tab, "Delete Alpha (keep at least one page visible)").HasAttribute("disabled"));

        pages.Failure = new TimeoutException();
        await Label(tab, "Move Alpha down").ClickAsync(new());
        Assert.Contains("Couldn't update your pages. Try again.", tab.Find("[data-state=pages-write-error]").TextContent);
    }

    private static CustomPage Page(string id, string title, bool hidden = false) =>
        new(id, title, "page", "grid", 0, hidden, PageLayout.Empty);

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<CustomPagesSettingsTab> tab, string text) =>
        tab.FindAll("button, a").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement Label(IRenderedComponent<CustomPagesSettingsTab> tab, string label) =>
        tab.Find($"[aria-label=\"{label}\"]");

    private static BunitContext CreateContext(PagesFake pages)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        context.Services.AddLogging().AddSingleton<IUserPages>(pages).AddSingleton(failures)
            .AddSingleton(new PaneRoutes([new CustomPagePaneView()]))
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

        public Task<IReadOnlyList<CustomPage>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CustomPage>>([.. Pages.Select((page, i) => page with { Order = i })]);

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
