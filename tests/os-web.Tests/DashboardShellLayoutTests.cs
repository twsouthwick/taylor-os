using System.Reflection;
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
public sealed class DashboardShellLayoutTests
{
    [BrowserTheory]
    [InlineData("material", 320)]
    [InlineData("material", 1280)]
    [InlineData("fluent", 320)]
    [InlineData("fluent", 1280)]
    [InlineData("cupertino", 320)]
    [InlineData("cupertino", 1280)]
    public async Task SignedOutFooterSitsAtTheBottomWithoutOverlappingContent(string design, int width)
    {
        await using var ui = new BunitContext();
        ui.AddDashboardShell(narrow: width < 1280);
        ui.Services.AddPaneViews();
        ui.AddAuthorization();
        var layout = ui.Render<MainLayout>(parameters => parameters.Add(component => component.Body,
            builder => builder.AddMarkupContent(0, "<main><h1>Sign in</h1></main>")));
        var revision = typeof(MainLayout).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "GitRevision")?.Value;
        Assert.NotNull(revision);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(
            new() { ExecutablePath = BrowserTheoryAttribute.Executable, Headless = true });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 780 } });
        var html = PaneLayoutPage.Html(layout.Markup, includeHostStyles: true, design: design);
        await page.RouteAsync("https://shell.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://shell.test/");

        var footer = page.GetByRole(AriaRole.Contentinfo);
        await Assertions.Expect(footer).ToBeVisibleAsync();
        await AssertAtViewportBottomAsync(footer, 780);
        await Assertions.Expect(footer.Locator("code")).ToHaveTextAsync(revision);
        await Assertions.Expect(footer.Locator("code")).ToHaveCSSAsync("user-select", "text");
        Assert.True(await footer.EvaluateAsync<bool>("footer => footer.scrollWidth <= footer.clientWidth"));
        Assert.Equal(width, await page.EvaluateAsync<int>("document.documentElement.scrollWidth"));
        if (width == 320)
            Assert.True(await footer.EvaluateAsync<bool>("footer => footer.clientHeight > parseFloat(getComputedStyle(footer).paddingBottom) + parseFloat(getComputedStyle(footer).lineHeight)"));

        var main = page.GetByRole(AriaRole.Main);
        await main.EvaluateAsync("main => { main.style.minHeight = '150vh'; }");
        var longPageFooter = (await footer.BoundingBoxAsync())!;
        var longPageContent = (await main.BoundingBoxAsync())!;
        Assert.True(longPageFooter.Y >= longPageContent.Y + longPageContent.Height);
        Assert.True(longPageFooter.Y > 780);
        await page.EvaluateAsync("window.scrollTo(0, document.documentElement.scrollHeight)");
        await AssertAtViewportBottomAsync(footer, 780);
    }

    [BrowserTheory]
    [InlineData("material", 360, 780)]
    [InlineData("taylor", 390, 844)]
    [InlineData("material", 1280, 900)]
    [InlineData("fluent", 360, 780)]
    [InlineData("fluent", 1280, 900)]
    [InlineData("cupertino", 360, 780)]
    [InlineData("cupertino", 1280, 900)]
    public async Task DashboardChromeFitsTheViewportAndIndicatesKeyboardFocus(string design, int width, int height)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(
            new() { ExecutablePath = BrowserTheoryAttribute.Executable, Headless = true });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var narrow = width < 1280;
        var html = await RenderAsync(narrow, design);
        await page.RouteAsync("https://shell.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://shell.test/");

        var heading = page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Dashboard: Today" });
        var content = (await page.Locator("main h2").BoundingBoxAsync())!;
        var bar = page.Locator(".pane-sidebar");
        var sidebar = (await bar.BoundingBoxAsync())!;
        var shell = page.Locator(".app-shell");
        var footer = page.GetByRole(AriaRole.Contentinfo);
        await Assertions.Expect(footer).ToBeVisibleAsync();
        await AssertAtViewportBottomAsync(footer, height);
        var toasts = page.GetByRole(AriaRole.List, new() { Name = "Notifications" });
        var toastBox = (await toasts.BoundingBoxAsync())!;
        var shellBox = (await shell.BoundingBoxAsync())!;
        Assert.InRange(toastBox.Y - (shellBox.Y + shellBox.Height), 0, 1);
        Assert.InRange((await footer.BoundingBoxAsync())!.Y - (toastBox.Y + toastBox.Height), 0, 1);
        await toasts.EvaluateAsync("toasts => toasts.remove()");
        await AssertAtViewportBottomAsync(footer, height);
        shellBox = (await shell.BoundingBoxAsync())!;
        Assert.InRange((await footer.BoundingBoxAsync())!.Y - (shellBox.Y + shellBox.Height), 0, 1);
        Assert.Equal(width, await page.EvaluateAsync<int>("document.documentElement.scrollWidth"));

        Assert.True(await shell.EvaluateAsync<double>("shell => { shell.scrollTop = 300; return shell.scrollTop; }") > 0);
        await AssertAtViewportBottomAsync(footer, height);
        await Assertions.Expect(bar).ToHaveCSSAsync("position", "sticky");
        var stickyTop = narrow ? 0 : 16;
        Assert.InRange((await bar.BoundingBoxAsync())!.Y, stickyTop, stickyTop + 1);
        await shell.EvaluateAsync("shell => { shell.scrollTop = 0; }");

        if (!narrow)
        {
            Assert.True((await heading.BoundingBoxAsync())!.Height > 1);
            Assert.True(sidebar.X + sidebar.Width < content.X);
            await Assertions.Expect(page.Locator(".dashboard-header a")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator(".picker-status")).ToBeHiddenAsync();
            return;
        }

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

        var picker = page.Locator(".pane-picker");
        await picker.Locator("button").ClickAsync();
        await heading.FocusAsync();
        await Assertions.Expect(heading).ToBeFocusedAsync();
        await Assertions.Expect(picker).ToHaveCSSAsync("outline-style", "none");
        await page.Keyboard.PressAsync("Tab");
        await heading.FocusAsync();
        await Assertions.Expect(picker).ToHaveCSSAsync("outline-style", "solid");

        await Assertions.Expect(bar).ToHaveCSSAsync("background-color",
            await page.Locator("body").EvaluateAsync<string>("body => getComputedStyle(body).backgroundColor"));
    }

    private static async Task AssertAtViewportBottomAsync(ILocator footer, int height)
    {
        var box = (await footer.BoundingBoxAsync())!;
        Assert.InRange(box.Y + box.Height, height - 1, height + 1);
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
