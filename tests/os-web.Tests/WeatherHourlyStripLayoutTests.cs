using System.Text.Json;
using Bunit;
using Microsoft.Playwright;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using Xunit;
using WeatherCondition = TayOs.Weather.WeatherCondition;

namespace TayOs.Tests;

/// <summary>
/// Lays out Weather's hourly strip in Chromium with the app's styles for a full 48 hours, a daylight-saving change, missing
/// values and an empty forecast. It checks that the strip scrolls sideways (also from the keyboard) but never vertically,
/// that every value stays inside its hour, and that the page doesn't overflow.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class WeatherHourlyStripLayoutTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly WeatherCondition[] Skies = Enum.GetValues<WeatherCondition>();

    private static readonly (string Case, WeatherForecastControl Model)[] Cases =
    [
        ("full", Control(Pacific, Enumerable.Range(0, 48).Select(index => new HourlyForecast(Now.AddHours(index), index - 5, index * 2, 10 + index, 20 + index)
        {
            Condition = Skies[index % Skies.Length], IsDay = index % 24 < 10,
        }))),
        ("daylight-saving", Control(Eastern, Enumerable.Range(0, 6).Select(index =>
            new HourlyForecast(new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero).AddHours(index), 4, 30, 12, 30)))),
        ("missing", Control(Pacific, Enumerable.Range(0, 12).Select(index => new HourlyForecast(Now.AddHours(index), null, null, null, null)),
            TemperatureUnit.Fahrenheit)),
        ("empty", Control(Pacific, [])),
    ];

    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public async Task InitializeAsync()
    {
        if (BrowserTheoryAttribute.Executable is not { } executable)
            return;
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new() { ExecutablePath = executable, Headless = true });
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null)
            await _browser.DisposeAsync();
        _playwright?.Dispose();
    }

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(768)]
    [InlineData(1280)]
    [InlineData(1920)]
    public async Task TheStripScrollsSidewaysOnlyAndKeepsEveryValueInsideItsHour(int width)
    {
        var html = await RenderAsync();
        var page = await _browser!.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 1000 } });
        await page.RouteAsync("https://weather.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://weather.test/");

        var layout = (await page.EvaluateAsync<JsonElement>(Measure)).Deserialize<Layout>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.True(layout.PageWidth <= width, $"The page is {layout.PageWidth} px wide at {width} px.");
        Assert.Equal(Cases.Select(c => c.Case), layout.Strips.Select(strip => strip.Case));
        foreach (var strip in layout.Strips.Where(strip => strip.Case != "empty"))
        {
            Assert.NotNull(strip.Region);
            Assert.True(strip.Region.Right <= strip.Card.Right + 0.5, $"{strip.Case}: the strip leaves its card at {width} px.");
            Assert.Equal("hidden", strip.OverflowY);
            Assert.True(strip.ScrollHeight <= strip.ClientHeight, $"{strip.Case}: the strip scrolls vertically at {width} px.");
            Assert.All(strip.Overflowing, name => Assert.Fail($"{strip.Case}: {name} overflows its hour at {width} px."));
        }
        var full = layout.Strips[0];
        Assert.True(full.ScrollWidth > full.ClientWidth, $"The 48 hours don't scroll sideways at {width} px.");
        Assert.True(layout.Strips[^1].Empty, "The empty forecast isn't marked unavailable.");

        await page.FocusAsync("[data-case=full] .weather-hourly");
        await page.Keyboard.PressAsync("ArrowRight");
        await page.WaitForFunctionAsync("() => document.querySelector('[data-case=full] .weather-hourly').scrollLeft > 0");
    }

    private const string Measure = """
        () => {
            const box = element => { const r = element.getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom }; };
            return {
                pageWidth: document.documentElement.scrollWidth,
                strips: [...document.querySelectorAll('[data-case]')].map(wrapper => {
                    const region = wrapper.querySelector('.weather-hourly');
                    const overflowing = [];
                    for (const cell of wrapper.querySelectorAll('.weather-hourly__hour')) {
                        const outer = cell.getBoundingClientRect();
                        for (const part of cell.querySelectorAll(':scope > :not(.visually-hidden), .weather-hourly__marks > :not(.visually-hidden)')) {
                            const inner = part.getBoundingClientRect();
                            if (inner.left < outer.left - 0.5 || inner.right > outer.right + 0.5 || part.scrollWidth > part.clientWidth + 1)
                                overflowing.push(`${part.className} in ${cell.querySelector('time').textContent}`);
                        }
                    }
                    return {
                        case: wrapper.dataset.case,
                        card: box(wrapper.querySelector('.pane-card')),
                        region: region ? box(region) : null,
                        overflowY: region ? getComputedStyle(region).overflowY : null,
                        scrollWidth: region?.scrollWidth ?? 0,
                        clientWidth: region?.clientWidth ?? 0,
                        scrollHeight: region?.scrollHeight ?? 0,
                        clientHeight: region?.clientHeight ?? 0,
                        overflowing,
                        empty: !!wrapper.querySelector('[data-state=weather-hourly-unavailable]'),
                    };
                }),
            };
        }
        """;

    private static WeatherForecastControl Control(TimeZoneInfo zone, IEnumerable<HourlyForecast> hours, TemperatureUnit unit = TemperatureUnit.Celsius) =>
        new(new(zone, hours.ToArray(), []), Now, false, unit) { Now = Now.AddMinutes(30) };

    private static async Task<string> RenderAsync()
    {
        await using var ui = new BunitContext();
        var cards = Cases.Select(c => $"""<div data-case="{c.Case}">{ui.Render<WeatherForecastView>(parameters => parameters
            .Add(p => p.Context, new PaneViewContext([], null, default, default))
            .Add(p => p.Model, c.Model)).Markup}</div>""");
        // The 30 px inset matches the dashboard shell around a pane card on a phone.
        return PaneLayoutPage.Html($"""<main style="padding: 0 30px">{string.Concat(cards)}</main>""");
    }

    private sealed record Box(double Left, double Top, double Right, double Bottom);

    private sealed record Strip(string Case, Box Card, Box? Region, string? OverflowY, double ScrollWidth, double ClientWidth,
        double ScrollHeight, double ClientHeight, string[] Overflowing, bool Empty);

    private sealed record Layout(double PageWidth, Strip[] Strips);
}
