using Bunit;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Playwright;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Settings;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class SkiPassConditionsLayoutTests
{
    [BrowserTheory]
    [InlineData("material", 375)]
    [InlineData("material", 1280)]
    [InlineData("fluent", 375)]
    [InlineData("fluent", 1280)]
    [InlineData("cupertino", 375)]
    [InlineData("cupertino", 1280)]
    public async Task DirectionWarningsAndAgencyLinksFitTheirResortCard(string design, int width)
    {
        await using var ui = new BunitContext();
        ui.Services.AddLogging().AddSingleton(TimeProvider.System).AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton(new PaneRoutes([new SettingsPaneView([new ConnectionsSection()])]));
        var resort = new FixtureResort();
        var feature = Substitute.For<IPassConditionsFeature>();
        feature.ReadAsync(Arg.Any<CancellationToken>()).Returns(new PassConditionsReport([
            Pass("First Pass", "Closed for the season", PassRestrictionKind.Closed, 2),
            Pass("Second Pass", "Chains required for all vehicles except all-wheel drive", PassRestrictionKind.Restricted, 10),
            Pass("Third Pass", "No restrictions", PassRestrictionKind.None, 55),
        ]));
        resort.Features.Set(feature);
        var card = ui.Render<SkiResortCard>(p => p
            .Add(x => x.Context, new PaneViewContext([], null, default, default))
            .Add(x => x.Model, new SkiResortCardControl(resort, SkiElevationUnit.Feet,
                [new SkiResortCardRegion<IPassConditionsFeature, PassConditionsRegion>("pass-conditions")])));
        var html = PaneLayoutPage.Html($"""<main style="padding: 0 30px">{card.Markup}</main>""", design: design);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            ExecutablePath = BrowserTheoryAttribute.Executable, Headless = true,
        });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 800 } });
        await page.RouteAsync("https://ski.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://ski.test/");

        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Mountain pass conditions" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "First Pass" })).ToBeVisibleAsync();
        await Expect(page.Locator(".pass-list > li")).ToHaveCountAsync(3);
        Assert.True(await page.EvaluateAsync<bool>("""
            () => {
                const card = document.querySelector('.ski-resort').getBoundingClientRect();
                const closed = getComputedStyle(document.querySelector('.pass-closed'));
                const restricted = getComputedStyle(document.querySelector('.pass-restricted'));
                return document.documentElement.scrollWidth <= innerWidth
                    && closed.borderInlineStartWidth === '3px' && restricted.borderInlineStartWidth === '3px'
                    && [...document.querySelectorAll('.pass-list > li, .pass-meta, .pass-restrictions dd')].every(item => {
                        const box = item.getBoundingClientRect();
                        return box.width > 0 && box.height > 0 && box.left >= card.left && box.right <= card.right
                            && item.scrollWidth <= item.clientWidth;
                    });
            }
            """));
    }

    private static MountainPassCondition Pass(string name, string text, PassRestrictionKind kind, double distance) =>
        new(name, distance, 1200, "Snow and ice, with compacted snow in places.", [
            new("Eastbound", text, kind), new("Westbound", "No restrictions", PassRestrictionKind.None),
        ], -5, new(2026, 12, 29, 1, 0, 0, TimeSpan.FromHours(-8)), new("https://roads.example.test/pass"), new("WSDOT"));

    private sealed class FixtureResort : ISkiResort
    {
        public long Id => 1;
        public string Name => "Fixture Resort";
        public double Latitude => 47.5;
        public double Longitude => -121.65;
        public double? Elevation => 1400;
        public Uri? Link => null;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }
}
