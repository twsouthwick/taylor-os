using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Playwright;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// A pane that opts into a sheet shows the selected item's detail over the list on narrow panes, with the rail sheet's
/// dialog, dismissal and focus handling, and keeps list and detail side by side on wide panes.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class PaneDetailSheetBrowserTests(ChromiumFixture chromium) : IClassFixture<ChromiumFixture>
{
    private const string Script = """
        async ({ open }) => {
            const module = await import('/_content/TayOs.Panes/pane-layout.js');
            window.paneLayout = module;
            window.sheetCalls = [];
            const owner = { invokeMethodAsync: (name, ...args) => { window.sheetCalls.push([name, ...args]); return Promise.resolve(); } };
            const layout = document.querySelector('.pane-layout');
            const row = document.querySelector('.pane-layout__main button[data-row="second"]');
            row.focus();
            const title = layout.querySelector('.pane-layout__sheet-title');
            window.openSheet = () => { row.focus(); return module.openDetailSheet(layout, owner, title.id); };
            return open ? window.openSheet() : null;
        }
        """;

    [BrowserTheory]
    [InlineData(360, "material")]
    [InlineData(390, "material")]
    [InlineData(360, "fluent")]
    [InlineData(390, "fluent")]
    [InlineData(360, "cupertino")]
    [InlineData(390, "cupertino")]
    public async Task NarrowPaneRaisesTheDetailAsAModalSheet(int width, string design)
    {
        // Arrange
        await using var context = await OpenAsync(width, design, PaneDetailPresentation.Sheet);
        var page = context.Pages.Single();

        // Act
        var opened = await page.EvaluateAsync<bool>(Script, new { open = true });

        // Assert
        Assert.True(opened);
        var sheet = await SheetAsync(page);
        Assert.True(sheet.Open);
        Assert.Equal("dialog", sheet.Role);
        Assert.Equal("true", sheet.Modal);
        Assert.Equal("Second item details", sheet.Name);
        Assert.Equal("pane-layout__sheet-title", sheet.Focused);
        Assert.Equal(sheet.ViewportHeight, sheet.Bottom, 1);
        Assert.True(sheet.Top > 0, "A default sheet leaves the list visible above it.");
        Assert.True(sheet.ListVisible, "The list stays in place behind the sheet.");
        Assert.True(sheet.CloseVisible, "The sheet has a visible close button.");
        Assert.False(sheet.ScrollsPage);
    }

    [BrowserTheory]
    [InlineData(360, "material", "escape")]
    [InlineData(390, "material", "escape")]
    [InlineData(360, "fluent", "escape")]
    [InlineData(390, "fluent", "escape")]
    [InlineData(360, "cupertino", "escape")]
    [InlineData(390, "cupertino", "escape")]
    [InlineData(360, "material", "outside")]
    [InlineData(390, "material", "outside")]
    [InlineData(360, "fluent", "outside")]
    [InlineData(390, "fluent", "outside")]
    [InlineData(360, "cupertino", "outside")]
    [InlineData(390, "cupertino", "outside")]
    public async Task EscapeOrAClickOutsideClosesTheSheetAndReturnsFocusToTheRow(int width, string design, string dismissal)
    {
        // Arrange
        await using var context = await OpenAsync(width, design, PaneDetailPresentation.Sheet);
        var page = context.Pages.Single();
        await page.EvaluateAsync<bool>(Script, new { open = true });

        // Act
        if (dismissal == "escape")
            await page.Keyboard.PressAsync("Escape");
        else
            await page.Mouse.ClickAsync(width / 2, 10);

        // Assert
        Assert.False((await SheetAsync(page)).Open);
        Assert.Equal("second", await page.EvaluateAsync<string>("() => document.activeElement.dataset.row"));
        Assert.Equal("""[["DetailSheetClosed",true]]""", await page.EvaluateAsync<string>("() => JSON.stringify(window.sheetCalls)"));
        Assert.Equal("region", await page.EvaluateAsync<string>("() => document.querySelector('.pane-layout__detail').getAttribute('role')"));
    }

    [BrowserTheory]
    [InlineData(360, "material")]
    [InlineData(390, "material")]
    [InlineData(360, "fluent")]
    [InlineData(390, "fluent")]
    [InlineData(360, "cupertino")]
    [InlineData(390, "cupertino")]
    public async Task ClosingFromDotNetKeepsTheRenamedRegionAndNeedsNoCallback(int width, string design)
    {
        // Arrange
        await using var context = await OpenAsync(width, design, PaneDetailPresentation.Sheet);
        var page = context.Pages.Single();
        await page.EvaluateAsync<bool>(Script, new { open = true });
        // Blazor can rename the region while the sheet is open; closing keeps the new name.
        await page.EvaluateAsync("() => document.querySelector('.pane-layout__detail').setAttribute('aria-label', 'First item details')");

        // Act
        // The close button and browser Back close the sheet from .NET, which needs no callback.
        await page.EvaluateAsync("() => window.paneLayout.closeDetailSheet(document.querySelector('.pane-layout'))");

        // Assert
        Assert.False((await SheetAsync(page)).Open);
        Assert.Equal("First item details", await page.EvaluateAsync<string>(
            "() => document.querySelector('.pane-layout__detail').getAttribute('aria-label')"));
        Assert.Equal("second", await page.EvaluateAsync<string>("() => document.activeElement.dataset.row"));
        Assert.Equal(0, await page.EvaluateAsync<int>("() => window.sheetCalls.length"));
    }

    [BrowserTheory]
    [InlineData(360, "material")]
    [InlineData(390, "material")]
    [InlineData(360, "fluent")]
    [InlineData(390, "fluent")]
    [InlineData(360, "cupertino")]
    [InlineData(390, "cupertino")]
    public async Task AClosedSheetsDetailNeverShowsInlineOnceThePaneStopsRequestingIt(int width, string design)
    {
        // Arrange
        await using var context = await OpenAsync(width, design, PaneDetailPresentation.Sheet);
        var page = context.Pages.Single();
        await page.EvaluateAsync<bool>(Script, new { open = true });
        await page.EvaluateAsync("() => window.paneLayout.closeDetailSheet(document.querySelector('.pane-layout'))");

        // Act
        await page.EvaluateAsync("() => document.querySelector('.pane-layout__grid').removeAttribute('data-list-detail')");

        // Assert
        Assert.Equal(0, await page.EvaluateAsync<int>(
            "() => document.querySelector('.pane-layout__detail').getClientRects().length"));
        Assert.Equal("second", await page.EvaluateAsync<string>("() => document.activeElement.dataset.row"));
    }

    [BrowserTheory]
    [InlineData(360, "material")]
    [InlineData(390, "fluent")]
    [InlineData(390, "cupertino")]
    public async Task TallSheetFillsThePaneHeightAndScrollsInsideItself(int width, string design)
    {
        // Arrange
        await using var context = await OpenAsync(width, design, PaneDetailPresentation.TallSheet, longDetail: true);
        var page = context.Pages.Single();

        // Act
        var opened = await page.EvaluateAsync<bool>(Script, new { open = true });

        // Assert
        Assert.True(opened);
        var sheet = await SheetAsync(page);
        Assert.True(sheet.Open);
        Assert.Equal(0, sheet.Top, 1);
        Assert.Equal(sheet.ViewportHeight, sheet.Bottom, 1);
        Assert.True(sheet.ScrollsInside, "A long tall sheet scrolls inside itself.");
    }

    [BrowserTheory]
    [InlineData(1280, "material")]
    [InlineData(1280, "fluent")]
    [InlineData(1280, "cupertino")]
    public async Task WidePaneKeepsTheDetailBesideTheList(int width, string design)
    {
        // Arrange
        await using var context = await OpenAsync(width, design, PaneDetailPresentation.Sheet);
        var page = context.Pages.Single();

        // Act
        var opened = await page.EvaluateAsync<bool>(Script, new { open = true });

        // Assert
        Assert.False(opened);
        Assert.True(await page.EvaluateAsync<bool>("""
            () => {
                const main = document.querySelector('.pane-layout__main').getBoundingClientRect();
                const detail = document.querySelector('.pane-layout__detail');
                const box = detail.getBoundingClientRect();
                return !detail.matches(':popover-open') && box.width > 0 && box.left >= main.right
                    && detail.querySelector('.pane-layout__sheet-head').getClientRects().length === 0;
            }
            """));
    }

    [BrowserTheory]
    [InlineData(390, "material")]
    public async Task SheetRespectsReducedMotion(int width, string design)
    {
        // Arrange
        await using var context = await OpenAsync(width, design, PaneDetailPresentation.Sheet, reducedMotion: true);
        var page = context.Pages.Single();

        // Act
        var opened = await page.EvaluateAsync<bool>(Script, new { open = true });

        // Assert
        Assert.True(opened);
        Assert.Equal("none", await page.EvaluateAsync<string>(
            "() => getComputedStyle(document.querySelector('.pane-layout__detail')).animationName"));
    }

    private static async Task<SheetState> SheetAsync(IPage page) => await page.EvaluateAsync<SheetState>("""
        async () => {
            const detail = document.querySelector('.pane-layout__detail');
            await Promise.all(detail.getAnimations().map(animation => animation.finished));
            const box = detail.getBoundingClientRect();
            const main = document.querySelector('.pane-layout__main').getBoundingClientRect();
            const labelledBy = detail.getAttribute('aria-labelledby');
            const close = detail.querySelector('.pane-layout__sheet-close');
            return {
                open: detail.matches(':popover-open'),
                role: detail.getAttribute('role') ?? '',
                modal: detail.getAttribute('aria-modal') ?? '',
                name: labelledBy ? document.getElementById(labelledBy).textContent : '',
                focused: document.activeElement?.className?.split(' ')[0] ?? '',
                top: box.top,
                bottom: box.bottom,
                viewportHeight: innerHeight,
                listVisible: main.height > 0,
                closeVisible: !!close && close.getClientRects().length > 0,
                scrollsInside: detail.scrollHeight > detail.clientHeight && getComputedStyle(detail).overflowY === 'auto',
                scrollsPage: document.documentElement.scrollWidth > innerWidth,
            };
        }
        """);

    private async Task<IBrowserContext> OpenAsync(int width, string design, PaneDetailPresentation presentation,
        bool longDetail = false, bool reducedMotion = false)
    {
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        RenderFragment list = builder =>
        {
            builder.AddMarkupContent(0, """
                <ul class="fixture-list">
                  <li><button type="button" data-row="first">First item</button></li>
                  <li><button type="button" data-row="second" aria-current="true">Second item</button></li>
                </ul>
                """);
        };
        var paragraphs = string.Concat(Enumerable.Repeat("<p>Detail line for a long form.</p>", longDetail ? 80 : 1));
        RenderFragment detail = builder => builder.AddMarkupContent(0, $"<label>Name <input></label>{paragraphs}");
        var layout = ui.Render<PaneLayout>(parameters => parameters
            .Add(component => component.Label, "Items")
            .Add(component => component.ChildContent, list)
            .Add(component => component.Detail, detail)
            .Add(component => component.DetailLabel, "Second item details")
            .Add(component => component.DetailRequest, 1)
            .Add(component => component.DetailPresentation, presentation));
        var html = PaneLayoutPage.Html($"""<main style="padding: 0 12px">{layout.Markup}</main>""", design: design);

        var context = await chromium.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = 800 },
            ReducedMotion = reducedMotion ? ReducedMotion.Reduce : ReducedMotion.NoPreference,
        });
        var page = await context.NewPageAsync();
        await page.RouteAsync("https://sheet.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://sheet.test/");
        return context;
    }

    private sealed class SheetState
    {
        public bool Open { get; set; }
        public string Role { get; set; } = "";
        public string Modal { get; set; } = "";
        public string Name { get; set; } = "";
        public string Focused { get; set; } = "";
        public double Top { get; set; }
        public double Bottom { get; set; }
        public double ViewportHeight { get; set; }
        public bool ListVisible { get; set; }
        public bool CloseVisible { get; set; }
        public bool ScrollsInside { get; set; }
        public bool ScrollsPage { get; set; }
    }
}
