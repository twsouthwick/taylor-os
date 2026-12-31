using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using TayOs.Components;
using TayOs.Components.Layout;
using TayOs.Components.Panes;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class DashboardShellLayoutTests(ChromiumFixture chromium) : IClassFixture<ChromiumFixture>
{
    [BrowserTheory]
    [InlineData("material", 320)]
    [InlineData("material", 1280)]
    [InlineData("fluent", 320)]
    [InlineData("fluent", 1280)]
    [InlineData("cupertino", 320)]
    [InlineData("cupertino", 1280)]
    public async Task SignedOutLayoutDoesNotExposeTheRevision(string design, int width)
    {
        // Arrange
        await using var context = await NewPageAsync(await RenderSignedOutAsync(width < 1280, design), width, 780);
        var page = context.Pages.Single();

        // Act
        await page.GotoAsync("https://shell.test/");

        // Assert
        await Assertions.Expect(page.GetByRole(AriaRole.Contentinfo)).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByText("Git revision:", new() { Exact = false })).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Sign in" })).ToBeVisibleAsync();
        Assert.Equal(width, await page.EvaluateAsync<int>("document.documentElement.scrollWidth"));
    }

    [BrowserTheory]
    [InlineData("material", 320)]
    [InlineData("material", 1280)]
    [InlineData("fluent", 320)]
    [InlineData("fluent", 1280)]
    [InlineData("cupertino", 320)]
    [InlineData("cupertino", 1280)]
    public async Task SignedOutLayoutCanScrollLongContent(string design, int width)
    {
        // Arrange
        await using var context = await NewPageAsync(await RenderSignedOutAsync(width < 1280, design), width, 780);
        var page = context.Pages.Single();
        await page.GotoAsync("https://shell.test/");
        var main = page.GetByRole(AriaRole.Main);
        await main.EvaluateAsync("main => { main.style.minHeight = '150vh'; }");
        var bottomBeforeScrolling = await main.EvaluateAsync<double>("element => element.getBoundingClientRect().bottom");

        // Act
        await page.EvaluateAsync("window.scrollTo(0, document.documentElement.scrollHeight)");

        // Assert
        Assert.True(bottomBeforeScrolling > 780);
        Assert.InRange(await main.EvaluateAsync<double>("element => element.getBoundingClientRect().bottom"), 1, 780);
    }

    [BrowserTheory]
    [InlineData("material", 360, 780)]
    [InlineData("fluent", 390, 844)]
    [InlineData("material", 1280, 900)]
    [InlineData("fluent", 360, 780)]
    [InlineData("fluent", 1280, 900)]
    [InlineData("cupertino", 360, 780)]
    [InlineData("cupertino", 1280, 900)]
    public async Task NotificationsSitAtTheViewportBottomJustBelowTheShell(string design, int width, int height)
    {
        // Arrange
        await using var context = await NewPageAsync(await RenderAsync(width < 1280, design), width, height);
        var page = context.Pages.Single();

        // Act
        await page.GotoAsync("https://shell.test/");

        // Assert
        await Assertions.Expect(page.GetByRole(AriaRole.Contentinfo)).ToHaveCountAsync(0);
        var toasts = page.GetByRole(AriaRole.List, new() { Name = "Notifications" });
        await AssertAtViewportBottomAsync(toasts, height);
        var toastBox = (await toasts.BoundingBoxAsync())!;
        var shellBox = (await page.Locator(".app-shell").BoundingBoxAsync())!;
        Assert.InRange(toastBox.Y - (shellBox.Y + shellBox.Height), 0, 1);
    }

    [BrowserTheory]
    [InlineData("material", 360, 780)]
    [InlineData("fluent", 390, 844)]
    [InlineData("material", 1280, 900)]
    [InlineData("fluent", 360, 780)]
    [InlineData("fluent", 1280, 900)]
    [InlineData("cupertino", 360, 780)]
    [InlineData("cupertino", 1280, 900)]
    public async Task TheShellFillsTheViewportAndKeepsTheSidebarStickyWhileItScrolls(string design, int width, int height)
    {
        // Arrange
        await using var context = await NewPageAsync(await RenderAsync(width < 1280, design), width, height);
        var page = context.Pages.Single();
        await page.GotoAsync("https://shell.test/");
        await page.GetByRole(AriaRole.List, new() { Name = "Notifications" }).EvaluateAsync("toasts => toasts.remove()");
        var shell = page.Locator(".app-shell");
        var bar = page.Locator(".pane-sidebar");

        // Act
        var restingBox = (await shell.BoundingBoxAsync())!;
        var scrollTop = await shell.EvaluateAsync<double>("shell => { shell.scrollTop = 300; return shell.scrollTop; }");

        // Assert
        Assert.InRange(restingBox.Y + restingBox.Height, height - 1, height + 1);
        Assert.Equal(width, await page.EvaluateAsync<int>("document.documentElement.scrollWidth"));
        Assert.True(scrollTop > 0);
        await AssertAtViewportBottomAsync(shell, height);
        await Assertions.Expect(bar).ToHaveCSSAsync("position", "sticky");
        var stickyTop = width < 1280 ? 0 : 16;
        Assert.InRange((await bar.BoundingBoxAsync())!.Y, stickyTop, stickyTop + 1);
    }

    [BrowserTheory]
    [InlineData("material", 1280, 900)]
    [InlineData("fluent", 1280, 900)]
    [InlineData("cupertino", 1280, 900)]
    public async Task WideChromeShowsTheHeaderBesideTheSidebar(string design, int width, int height)
    {
        // Arrange
        await using var context = await NewPageAsync(await RenderAsync(narrow: false, design), width, height);
        var page = context.Pages.Single();

        // Act
        await page.GotoAsync("https://shell.test/");

        // Assert
        var heading = page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Dashboard: Today" });
        var content = (await page.Locator("main h2").BoundingBoxAsync())!;
        var sidebar = (await page.Locator(".pane-sidebar").BoundingBoxAsync())!;
        Assert.True((await heading.BoundingBoxAsync())!.Height > 1);
        Assert.True(sidebar.X + sidebar.Width < content.X);
        await Assertions.Expect(page.Locator(".dashboard-header a")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".picker-status")).ToBeHiddenAsync();
    }

    [BrowserTheory]
    [InlineData("material", 360, 780)]
    [InlineData("fluent", 390, 844)]
    [InlineData("fluent", 360, 780)]
    [InlineData("cupertino", 360, 780)]
    public async Task NarrowChromeCollapsesTheHeaderIntoAPaneChip(string design, int width, int height)
    {
        // Arrange
        await using var context = await NewPageAsync(await RenderAsync(narrow: true, design), width, height);
        var page = context.Pages.Single();

        // Act
        await page.GotoAsync("https://shell.test/");

        // Assert
        var content = (await page.Locator("main h2").BoundingBoxAsync())!;
        var bar = page.Locator(".pane-sidebar");
        var sidebar = (await bar.BoundingBoxAsync())!;
        Assert.InRange(content.Y - (sidebar.Y + sidebar.Height), 0, 24);
        await Assertions.Expect(page.Locator(".dashboard-header")).ToHaveCSSAsync("clip-path", "inset(50%)");
        var chip = page.GetByRole(AriaRole.Button, new() { Name = "Today Switch pane" });
        await Assertions.Expect(chip).ToBeVisibleAsync();
        await Assertions.Expect(chip.Locator(".pane-chip-title")).ToHaveCSSAsync("clip-path", "inset(50%)");
        var chipBox = (await chip.BoundingBoxAsync())!;
        Assert.InRange(chipBox.Width, 44, 72);
        Assert.InRange(chipBox.Height, 44, 56);
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "Queue: 1 running / 0 queued" }))
            .ToHaveAttributeAsync("href", "./queue");
        await Assertions.Expect(page.Locator(".dashboard-header a")).ToBeHiddenAsync();
        await Assertions.Expect(bar).ToHaveCSSAsync("background-color",
            await page.Locator("body").EvaluateAsync<string>("body => getComputedStyle(body).backgroundColor"));
    }

    [BrowserTheory]
    [InlineData("material", 360, 780, "pointer", "none")]
    [InlineData("fluent", 390, 844, "pointer", "none")]
    [InlineData("fluent", 360, 780, "pointer", "none")]
    [InlineData("cupertino", 360, 780, "pointer", "none")]
    [InlineData("material", 360, 780, "keyboard", "solid")]
    [InlineData("fluent", 390, 844, "keyboard", "solid")]
    [InlineData("fluent", 360, 780, "keyboard", "solid")]
    [InlineData("cupertino", 360, 780, "keyboard", "solid")]
    public async Task TheNarrowPanePickerShowsAFocusRingOnlyAfterKeyboardUse(string design, int width, int height, string input, string outline)
    {
        // Arrange
        await using var context = await NewPageAsync(await RenderAsync(narrow: true, design), width, height);
        var page = context.Pages.Single();
        await page.GotoAsync("https://shell.test/");
        var heading = page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Dashboard: Today" });
        var picker = page.Locator(".pane-picker");
        await picker.Locator("button").ClickAsync();

        // Act
        if (input == "keyboard")
            await page.Keyboard.PressAsync("Tab");
        await heading.FocusAsync();

        // Assert
        await Assertions.Expect(heading).ToBeFocusedAsync();
        await Assertions.Expect(picker).ToHaveCSSAsync("outline-style", outline);
    }

    private static async Task AssertAtViewportBottomAsync(ILocator element, int height)
    {
        var box = (await element.BoundingBoxAsync())!;
        Assert.InRange(box.Y + box.Height, height - 1, height + 1);
    }

    private async Task<IBrowserContext> NewPageAsync(string html, int width, int height)
    {
        var context = await chromium.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        await page.RouteAsync("https://shell.test/**", route => PaneLayoutPage.Serve(route, html));
        return context;
    }

    private static async Task<string> RenderSignedOutAsync(bool narrow, string design)
    {
        await using var ui = new BunitContext();
        ui.AddDashboardShell(narrow: narrow);
        ui.Services.AddPaneViews();
        ui.AddAuthorization();
        var layout = ui.Render<MainLayout>(parameters => parameters.Add(component => component.Body,
            builder => builder.AddMarkupContent(0, "<main><h1>Sign in</h1></main>")));
        return PaneLayoutPage.Html(layout.Markup, includeHostStyles: true, design: design);
    }

    private static async Task<string> RenderAsync(bool narrow, string design)
    {
        await using var ui = new BunitContext();
        ui.AddDashboardShell(narrow: narrow);
        ui.Services.AddPaneViews();
        ui.AddAuthorization().SetAuthorized("owner").SetPolicies(OwnerIdentity.Policy);
        var content = new PaneControlPage(_ => builder => builder.AddMarkupContent(0, """
            <section class="tab-section" style="min-height: 150vh"><h2>Today</h2></section>
            """), new([], null, default, default));
        DashboardTab[] tabs =
        [
            new() { Id = "today", Title = "Today", Icon = "", ControlPage = content },
            new() { Id = "workstreams", Title = "Queue", Icon = "", ShowsWorkQueue = true, ControlPage = content },
        ];
        var layout = ui.Render<MainLayout>(parameters => parameters.Add(component => component.Body, builder =>
        {
            builder.OpenComponent<DashboardShell>(0);
            builder.AddComponentParameter(1, nameof(DashboardShell.Tabs), tabs);
            builder.AddComponentParameter(2, nameof(DashboardShell.WorkItems), new WorkItemProgress[]
            {
                new("job-1", "test", "Test job", WorkItemStatus.Running, 0, "Running", DateTimeOffset.UnixEpoch, [], []),
            });
            builder.CloseComponent();
        }));
        await ui.Services.GetRequiredService<PaneNotifications>().ShowAsync(new("Test warning", NotificationSeverity.Warning));
        return PaneLayoutPage.Html(layout.Markup, includeHostStyles: true, design: design);
    }
}
