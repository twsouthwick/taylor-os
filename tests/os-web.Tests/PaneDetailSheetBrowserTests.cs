using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Playwright;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// A pane that opts into a sheet shows the selected item's detail over the list on narrow panes, with the rail sheet's
/// dialog, dismissal and focus handling, and keeps list and detail side by side on wide panes.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class PaneDetailSheetBrowserTests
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
    public async Task NarrowPaneRaisesTheDetailAsAModalSheetThatClosesAndReturnsFocus(int width, string design)
    {
        await using var page = await OpenAsync(width, design, PaneDetailPresentation.Sheet);

        Assert.True(await page.Page.EvaluateAsync<bool>(Script, new { open = true }));

        var sheet = await SheetAsync(page.Page);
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

        await page.Page.Keyboard.PressAsync("Escape");

        Assert.False((await SheetAsync(page.Page)).Open);
        Assert.Equal("second", await page.Page.EvaluateAsync<string>("() => document.activeElement.dataset.row"));
        Assert.Equal("""[["DetailSheetClosed",true]]""", await page.Page.EvaluateAsync<string>("() => JSON.stringify(window.sheetCalls)"));
        Assert.Equal("region", await page.Page.EvaluateAsync<string>("() => document.querySelector('.pane-layout__detail').getAttribute('role')"));

        Assert.True(await page.Page.EvaluateAsync<bool>("() => window.openSheet()"));
        await page.Page.Mouse.ClickAsync(width / 2, 10);

        Assert.False((await SheetAsync(page.Page)).Open);
        Assert.Equal("second", await page.Page.EvaluateAsync<string>("() => document.activeElement.dataset.row"));
        Assert.Equal(2, await page.Page.EvaluateAsync<int>("() => window.sheetCalls.filter(call => call[1] === true).length"));

        // The close button and browser Back close the sheet from .NET, which needs no callback.
        Assert.True(await page.Page.EvaluateAsync<bool>("() => window.openSheet()"));
        // Blazor can rename the region while the sheet is open; closing keeps the new name.
        await page.Page.EvaluateAsync("() => document.querySelector('.pane-layout__detail').setAttribute('aria-label', 'First item details')");
        await page.Page.EvaluateAsync("() => window.paneLayout.closeDetailSheet(document.querySelector('.pane-layout'))");

        Assert.False((await SheetAsync(page.Page)).Open);
        Assert.Equal("First item details", await page.Page.EvaluateAsync<string>(
            "() => document.querySelector('.pane-layout__detail').getAttribute('aria-label')"));
        // A closed sheet's detail never shows inline below the list, even once the pane stops requesting it.
        await page.Page.EvaluateAsync("() => document.querySelector('.pane-layout__grid').removeAttribute('data-list-detail')");
        Assert.Equal(0, await page.Page.EvaluateAsync<int>(
            "() => document.querySelector('.pane-layout__detail').getClientRects().length"));
        Assert.Equal("second", await page.Page.EvaluateAsync<string>("() => document.activeElement.dataset.row"));
        Assert.Equal(2, await page.Page.EvaluateAsync<int>("() => window.sheetCalls.length"));
    }

    [BrowserTheory]
    [InlineData(360, "material")]
    [InlineData(390, "fluent")]
    [InlineData(390, "cupertino")]
    public async Task TallSheetFillsThePaneHeightAndScrollsInsideItself(int width, string design)
    {
        await using var page = await OpenAsync(width, design, PaneDetailPresentation.TallSheet, longDetail: true);

        Assert.True(await page.Page.EvaluateAsync<bool>(Script, new { open = true }));

        var sheet = await SheetAsync(page.Page);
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
        await using var page = await OpenAsync(width, design, PaneDetailPresentation.Sheet);

        Assert.False(await page.Page.EvaluateAsync<bool>(Script, new { open = true }));

        Assert.True(await page.Page.EvaluateAsync<bool>("""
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
        await using var page = await OpenAsync(width, design, PaneDetailPresentation.Sheet, reducedMotion: true);

        Assert.True(await page.Page.EvaluateAsync<bool>(Script, new { open = true }));

        Assert.Equal("none", await page.Page.EvaluateAsync<string>(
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

    private static async Task<OpenPage> OpenAsync(int width, string design, PaneDetailPresentation presentation,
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

        var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new()
        {
            ViewportSize = new() { Width = width, Height = 800 },
            ReducedMotion = reducedMotion ? ReducedMotion.Reduce : ReducedMotion.NoPreference,
        });
        await page.RouteAsync("https://sheet.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://sheet.test/");
        return new(playwright, browser, page);
    }

    private sealed record OpenPage(IPlaywright Playwright, IBrowser Browser, IPage Page) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Browser.DisposeAsync();
            Playwright.Dispose();
        }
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
