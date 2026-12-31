using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Playwright;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Traffic;
using TayOs.Components.Panes.Weather;
using TayOs.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class TrafficCameraMapLayoutTests(ChromiumFixture chromium) : IClassFixture<ChromiumFixture>
{
    [BrowserTheory]
    [InlineData(375, "material")]
    [InlineData(1280, "material")]
    [InlineData(375, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(375, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task TrafficAndWeatherMapControlsStayVisibleAndSeparate(int width, string design)
    {
        // Arrange
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var context = new PaneViewContext([], null, default, default);
        var traffic = ui.Render<TrafficCameraMap>(parameters => parameters
            .Add(component => component.Context, context)
            .Add(component => component.Model, new TrafficMapControl(
                [new(15, 15, [Camera("a", "Ramp overhead"), Camera("b", "Ramp other direction")], false),
                 new(15, 47, [Camera("c", "Main crossing")], false),
                 new(85, 85, [Camera("d", "Bridge")], false)], [],
                new HashSet<string> { "fixture:a" }, "Cameras near Ramp overhead", "fixture:a",
                new PaneListControl("selection", PaneRegion.Main, "Cameras at this pin", "selection-title",
                    [new("a", "Ramp overhead", Actions: [new("Saved", default) { Disabled = true }]),
                     new("b", "Ramp other direction with a long road name at the waterfront pedestrian crossing",
                         Actions: [new("Add", default) { AccessibleLabel = "Add Ramp other direction" }])]),
                default, EventCallback.Factory.Create(this, () => { }))));
        var weather = ui.Render<WeatherOverview>(parameters => parameters
            .Add(component => component.Context, context)
            .Add(component => component.Model, new WeatherOverviewControl(
                [new(new(1, "Lisbon", null, null, 38.72, -9.14), "Home", "Home (Lisbon)", "15 °C", false, null),
                 new(new(2, "Cascais", null, null, 38.7, -9.42), "Coast", "Coast (Cascais)", "16 °C", false, null),
                 new(new(3, "Oslo", null, null, 59.91, 10.75), "Away", "Away (Oslo)", "3 °C", false, null)], default)));
        var html = PaneLayoutPage.Html($"""<main style="padding: 0 30px">{traffic.Markup}{weather.Markup}</main>""", design: design);

        await using var browserContext = await chromium.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        var page = await browserContext.NewPageAsync();
        await page.RouteAsync("https://maps.test/**", route => PaneLayoutPage.Serve(route, html));

        // Act
        await page.GotoAsync("https://maps.test/");

        // Assert
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Back to map pins" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "2 cameras near Ramp overhead, view cameras, 1 saved" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Add Ramp other direction" })).ToBeEnabledAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Saved", Exact = true })).ToBeDisabledAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "2 places nearby: Home, Coast" })).ToBeVisibleAsync();
        var layoutProblems = await page.EvaluateAsync<string[]>("""
            () => {
                const box = element => element.getBoundingClientRect();
                const overlap = (a, b) => a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom;
                const problems = [];
                const check = (mapSelector, pinSelector, dotSelector) => {
                    const map = document.querySelector(mapSelector);
                    const bounds = box(map);
                    const pins = [...map.querySelectorAll(pinSelector)];
                    const inside = rect => rect.left >= bounds.left && rect.right <= bounds.right &&
                        rect.top >= bounds.top && rect.bottom <= bounds.bottom;
                    pins.forEach((p, i) => {
                        const hit = box(p);
                        const dot = dotSelector ? box(p.querySelector(dotSelector)) : hit;
                        const hitWidth = Math.min(hit.right, bounds.right) - Math.max(hit.left, bounds.left);
                        const hitHeight = Math.min(hit.bottom, bounds.bottom) - Math.max(hit.top, bounds.top);
                        if (hitWidth < 24 || hitHeight < 24 || !inside(dot))
                            problems.push(`${mapSelector} pin ${i} misses hit size or bounds`);
                        if (pins.slice(i + 1).some(other => overlap(hit, box(other))))
                            problems.push(`${mapSelector} pin ${i} overlaps another pin`);
                    });
                };
                const outline = document.querySelector('.weather-overview__outline');
                if (document.documentElement.scrollWidth > innerWidth) problems.push("Page overflows horizontally");
                if (!outline.complete || outline.naturalWidth === 0) problems.push("Weather outline did not load");
                check('.traffic-map', '.traffic-map-pin');
                check('.weather-overview__map', '.weather-overview__pin', '.weather-overview__dot');
                return problems;
            }
            """);
        Assert.True(layoutProblems.Length == 0, $"{design} at {width}px: {string.Join("; ", layoutProblems)}");
    }

    private static TayOs.Traffic.TrafficCameraListing Camera(string id, string name) => new(id, name) { Source = "fixture" };
}
