using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Pages;
using Xunit;

namespace TayOs.Panes.Tests.Today;

public sealed partial class TodayTabTests
{
    private static readonly PageLayout NowNext = new([new PageRow([new PageColumn(["today-now-next"])])]);

    [Fact]
    public async Task ACustomPageRendersItsLayoutInItsStyleUnderItsTitle()
    {
        var (context, layouts, changes, _) = EditorContext();
        await using var _ = context;
        var pages = AddPages(context, new CustomPage("p1", "Mornings", "clock", "newspaper", 0, false, NowNext));
        layouts.Saved["p1"] = NowNext;

        var tab = RenderPage(context, "p1");

        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout.page-style-newspaper #today-now-next-heading")));
        Assert.Contains("Mornings", tab.Markup);
        Assert.DoesNotContain(">Page<", tab.Markup);

        pages.Pages[0] = pages.Pages[0] with { Title = "Evenings", LayoutStyleId = "focus" };
        await tab.InvokeAsync(() => changes.Publish(OwnerId, IUserPages.Changed));
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout.page-style-focus")));
        Assert.Contains("Evenings", tab.Markup);
    }

    [Fact]
    public async Task AnEmptyCustomPageShowsAnEmptyStateWhoseEditActionOpensTheEditor()
    {
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context, new CustomPage("p1", "Blank", "page", "grid", 0, false, PageLayout.Empty));

        var tab = RenderPage(context, "p1");

        tab.WaitForAssertion(() => Assert.Contains("This page is empty.", tab.Find("[data-state=custom-page-empty]").TextContent));
        Assert.Empty(tab.FindAll(".page-layout"));
        await tab.Find("[data-state=custom-page-empty] button").ClickAsync(new());
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".layout-editor")));

        await Button(tab, "Add row").ClickAsync(new());
        await tab.Find("#layout-editor-add-0-0").ChangeAsync(new() { Value = "today-now-next" });
        await Button(tab, "Add the chosen block to row 1, column 1").ClickAsync(new());
        await Button(tab, "Save layout").ClickAsync(new());

        Assert.Equal(("p1", (PageLayout?)NowNext), Assert.Single(layouts.Writes));
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout.page-style-grid #today-now-next-heading")));
    }

    [Fact]
    public async Task AnotherOwnersOrMissingPageShowsThatItDoesntExistWithoutLayoutCommands()
    {
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context);
        layouts.Saved["p2"] = NowNext;

        var tab = RenderPage(context, "p2");

        tab.WaitForAssertion(() => Assert.Contains("doesn't exist", tab.Find("[data-state=custom-page-missing]").TextContent));
        Assert.Empty(tab.FindAll(".page-layout"));
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Contains("Edit layout"));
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
        public Task<CustomPage?> GetAsync(string pageId, CancellationToken ct) => Task.FromResult(pages.FirstOrDefault(page => page.Id == pageId));
        public Task<CustomPage> CreateAsync(string title, string iconId, string layoutStyleId, PageLayout layout, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task UpdateAsync(string pageId, string title, string iconId, string layoutStyleId, int order, bool isHidden, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteAsync(string pageId, CancellationToken ct) => throw new NotSupportedException();
    }
}
