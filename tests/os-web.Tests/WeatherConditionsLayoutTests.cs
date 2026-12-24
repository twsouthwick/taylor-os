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
/// Lays out Weather's current conditions in Chromium with the app's styles for a full reading, a missing condition, missing
/// values and a stale reading, and checks that every part stays inside its card and the page doesn't overflow.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class WeatherConditionsLayoutTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private static readonly CurrentWeather Full = new(Now.AddMinutes(-45), 10, 7.4, 8, 91, 0.4)
    {
        Condition = WeatherCondition.Thunderstorm, IsDay = true,
    };
    private static readonly DailyForecast Today = new(new(2026, 12, 22), 12, 4, 60, 15, 35, null, null);

    private static readonly (string Case, WeatherConditionsControl Model)[] Cases =
    [
        ("full", new("Portland, Oregon, United States", Full, false) { TimeZone = Pacific, Today = Today }),
        ("no-condition", new("Home", Full with { Condition = null, IsDay = null }, false) { TimeZone = Pacific, Today = Today }),
        ("missing", new("Home", new(Now, null, null, null, null, null) { Condition = WeatherCondition.FreezingDrizzle }, false)
        {
            TimeZone = Pacific, Today = Today with { High = null, Low = null },
        }),
        ("stale", new("Home", Full, true) { Unit = TemperatureUnit.Fahrenheit, TimeZone = Pacific, Today = Today }),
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
    public async Task EveryReadingStaysInsideItsCardWithoutPageOverflow(int width)
    {
        var html = await RenderAsync();
        var page = await _browser!.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 1000 } });
        await page.RouteAsync("https://weather.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://weather.test/");

        var layout = (await page.EvaluateAsync<JsonElement>(Measure)).Deserialize<Layout>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.True(layout.PageWidth <= width, $"The page is {layout.PageWidth} px wide at {width} px.");
        Assert.Equal(Cases.Select(c => c.Case), layout.Cards.Select(card => card.Case));
        foreach (var card in layout.Cards)
        {
            var parts = card.Labels.Append(card.Sky).Append(card.Temperature).ToArray();
            Assert.All(parts, part =>
            {
                Assert.True(part.Box.Width > 0 && part.Box.Height > 0, $"{card.Case}: {part.Name} isn't visible at {width} px.");
                Assert.True(Inside(part.Box, card.Box), $"{card.Case}: {part.Name} is outside the card at {width} px.");
            });
            Assert.False(Overlap(card.Sky.Box, card.Temperature.Box), $"{card.Case}: the sky and temperature overlap at {width} px.");
            Assert.True(card.Temperature.FontSize > card.FactSize, $"{card.Case}: the temperature isn't prominent at {width} px.");
            Assert.Equal(["Wind", "Humidity", "Precipitation"], card.Labels.TakeLast(3).Select(label => label.Name));
        }
    }

    private const string Measure = """
        () => {
            const box = element => { const r = element.getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom }; };
            const part = (name, element) => ({ name, box: box(element), fontSize: parseFloat(getComputedStyle(element).fontSize) });
            return {
                pageWidth: document.documentElement.scrollWidth,
                cards: [...document.querySelectorAll('[data-case]')].map(wrapper => {
                    const card = wrapper.querySelector('.pane-card');
                    return {
                        case: wrapper.dataset.case,
                        box: box(card),
                        sky: part('Sky', card.querySelector('.weather-conditions__sky')),
                        temperature: part('Temperature', card.querySelector('.weather-conditions__now dd')),
                        factSize: parseFloat(getComputedStyle(card.querySelector('.weather-conditions__facts dd')).fontSize),
                        labels: [...card.querySelectorAll('dt')].map(dt => part(dt.textContent.trim(), dt)),
                    };
                }),
            };
        }
        """;

    private static async Task<string> RenderAsync()
    {
        await using var ui = new BunitContext();
        var cards = Cases.Select(c => $"""<div data-case="{c.Case}">{ui.Render<WeatherConditions>(parameters => parameters
            .Add(p => p.Context, new PaneViewContext([], null, default, default))
            .Add(p => p.Model, c.Model)).Markup}</div>""");
        // The 30 px inset matches the dashboard shell around a pane card on a phone.
        return PaneLayoutPage.Html($"""<main style="padding: 0 30px">{string.Concat(cards)}</main>""");
    }

    private static bool Overlap(Box a, Box b) => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    private static bool Inside(Box inner, Box outer) =>
        inner.Left >= outer.Left - 0.5 && inner.Right <= outer.Right + 0.5 && inner.Top >= outer.Top - 0.5 && inner.Bottom <= outer.Bottom + 0.5;

    private sealed record Box(double Left, double Top, double Right, double Bottom)
    {
        public double Width => Right - Left;
        public double Height => Bottom - Top;
    }

    private sealed record Part(string Name, Box Box, double FontSize);

    private sealed record Card(string Case, Box Box, Part Sky, Part Temperature, double FactSize, Part[] Labels);

    private sealed record Layout(double PageWidth, Card[] Cards);
}
