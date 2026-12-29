using Bunit;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Playwright;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class SkiSnowForecastLayoutTests
{
    [BrowserTheory]
    [InlineData("material", 375)]
    [InlineData("material", 1280)]
    [InlineData("fluent", 375)]
    [InlineData("fluent", 1280)]
    [InlineData("cupertino", 375)]
    [InlineData("cupertino", 1280)]
    public async Task TheSnowForecastFitsItsResortCard(string design, int width)
    {
        await using var ui = new BunitContext();
        ui.Services.AddLogging().AddSingleton(TimeProvider.System).AddSingleton(Substitute.For<IPaneFailures>());
        var resort = new FixtureResort();
        resort.Features.Set<ISnowForecastFeature>(new FixtureForecast());
        var card = ui.Render<SkiResortCard>(parameters => parameters
            .Add(p => p.Context, new PaneViewContext([], null, default, default))
            .Add(p => p.Model, new SkiResortCardControl(resort, SkiElevationUnit.Feet,
                [new SkiResortCardRegion<ISnowForecastFeature, SnowForecastRegion>("snow-forecast")])));
        var html = PaneLayoutPage.Html($"""<main style="padding: 0 30px">{card.Markup}</main>""", design: design);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            ExecutablePath = BrowserTheoryAttribute.Executable, Headless = true,
        });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 800 } });
        await page.RouteAsync("https://ski.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://ski.test/");

        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Forecast snowfall" })).ToBeVisibleAsync();
        await Expect(page.Locator(".snow-days dd")).ToHaveCountAsync(5);
        await Expect(page.Locator(".snow-days dd").Nth(2)).ToHaveTextAsync("Unavailable");
        Assert.True(await page.EvaluateAsync<bool>("""
            () => {
                const card = document.querySelector('.ski-resort').getBoundingClientRect();
                return document.documentElement.scrollWidth <= innerWidth
                    && getComputedStyle(document.querySelector('.snow-days')).display === 'grid'
                    && [...document.querySelectorAll('.snow-totals dd, .snow-days dd, .snow-source')].every(item => {
                        const box = item.getBoundingClientRect();
                        return box.width > 0 && box.height > 0 && box.left >= card.left && box.right <= card.right;
                    });
            }
            """));
    }

    private sealed class FixtureResort : ISkiResort
    {
        public long Id => 1;
        public string Name => "Mount Baker";
        public double Latitude => 48.86;
        public double Longitude => -121.67;
        public double? Elevation => 1400;
        public Uri? Link => null;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class FixtureForecast : ISnowForecastFeature
    {
        public SnowForecastCredit Credit { get; } = new("National Weather Service", new("https://forecast.example.test/"));

        public Task<SnowForecast?> ReadAsync(CancellationToken ct)
        {
            var asOf = new DateTimeOffset(2026, 12, 29, 1, 0, 0, TimeSpan.Zero);
            return Task.FromResult<SnowForecast?>(new(asOf, asOf, asOf.AddDays(5), 25.4, 58, [
                new(new(2026, 12, 28), 5), new(new(2026, 12, 29), 20.4), new(new(2026, 12, 30), null),
                new(new(2026, 12, 31), 10), new(new(2027, 1, 1), 0),
            ], 1400));
        }
    }
}
