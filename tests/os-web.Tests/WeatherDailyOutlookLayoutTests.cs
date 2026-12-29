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
/// Lays out Weather's 7-day outlook in Chromium with the app's styles for a full week, missing values and a uniform week,
/// and checks that each day's values, bar, wind and sun times stay inside the card without sideways scrolling, and that bars
/// share one scale.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class WeatherDailyOutlookLayoutTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    private static readonly DailyForecast[] Week =
    [
        Day(22, 12, 4, WeatherCondition.FreezingDrizzle, 60),
        Day(23, 9, 2, WeatherCondition.Showers, 40),
        Day(24, 6, -3, WeatherCondition.Snow, 100),
        Day(25, 8, 0, WeatherCondition.Cloudy, 10),
        Day(26, 18, 7, WeatherCondition.Thunderstorm, 0),
        Day(27, 14, 6, WeatherCondition.PartlyCloudy, 20),
        Day(28, 11, 5, WeatherCondition.Fog, 30),
    ];

    private static readonly (string Case, DailyForecast[] Days, TemperatureUnit Unit)[] Cases =
    [
        ("week", Week, TemperatureUnit.Celsius),
        ("missing", [Week[0] with { High = null, Condition = null, PrecipitationChance = null, WindSpeed = null, Sunrise = null }, Week[1] with { Low = null, High = null }, Week[2]], TemperatureUnit.Fahrenheit),
        ("uniform", Week.Select(day => day with { High = 10, Low = 10 }).ToArray(), TemperatureUnit.Celsius),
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
    public async Task EveryDayStaysInsideItsCardWithoutSidewaysScrolling(int width)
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
            Assert.True(card.ScrollWidth <= card.ClientWidth, $"{card.Case}: the outlook scrolls sideways at {width} px.");
            Assert.Equal(Cases.Single(c => c.Case == card.Case).Days.Length, card.Days.Length);
            foreach (var day in card.Days)
            {
                Assert.All(day.Parts, part =>
                {
                    Assert.True(part.Box.Width > 0 && part.Box.Height > 0, $"{card.Case} {day.Name}: {part.Name} isn't visible at {width} px.");
                    Assert.True(Inside(part.Box, card.Box), $"{card.Case} {day.Name}: {part.Name} is outside the card at {width} px.");
                });
                foreach (var (a, b) in day.Parts.SelectMany((a, i) => day.Parts.Skip(i + 1).Select(b => (a, b))))
                    Assert.False(Overlap(a.Box, b.Box), $"{card.Case} {day.Name}: {a.Name} and {b.Name} overlap at {width} px.");
                if (day.Bar is { } bar)
                    Assert.True(Inside(bar, day.Range), $"{card.Case} {day.Name}: the bar leaves its range at {width} px.");
            }
        }

        var week = layout.Cards[0].Days;
        Assert.All(week, day => Assert.Equal(week[0].Range.Left, day.Range.Left, 0.5));
        Assert.Equal(week[2].Range.Left, week[2].Bar!.Left, 0.5);
        Assert.Equal(week[4].Range.Right, week[4].Bar!.Right, 0.5);
        Assert.Equal([false, false, true], layout.Cards[1].Days.Select(day => day.Bar is not null));
        var uniform = layout.Cards[2].Days;
        Assert.All(uniform, day => Assert.Equal((day.Range.Left + day.Range.Right) / 2, (day.Bar!.Left + day.Bar.Right) / 2, 0.5));
    }

    private const string Measure = """
        () => {
            const box = element => { const r = element.getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom }; };
            const part = (name, element) => ({ name, box: box(element) });
            return {
                pageWidth: document.documentElement.scrollWidth,
                cards: [...document.querySelectorAll('[data-case]')].map(wrapper => {
                    const card = wrapper.querySelector('.pane-card');
                    const outlook = card.querySelector('.weather-daily');
                    return {
                        case: wrapper.dataset.case,
                        box: box(card),
                        scrollWidth: outlook.scrollWidth,
                        clientWidth: outlook.clientWidth,
                        days: [...outlook.querySelectorAll('.weather-daily__day')].map(day => {
                            const bar = day.querySelector('.weather-daily__bar');
                            return {
                                name: day.querySelector('.weather-daily__name time').textContent,
                                parts: [
                                    part('Day', day.querySelector('.weather-daily__name time')),
                                    part('Condition', day.querySelector('.weather-daily__sky')),
                                    part('Precipitation', day.querySelector('.weather-daily__precipitation')),
                                    part('Low', day.querySelector('.weather-daily__low')),
                                    part('Range', day.querySelector('.weather-daily__range')),
                                    part('High', day.querySelector('.weather-daily__high')),
                                    ...[...day.querySelectorAll('.weather-daily__fact')].map(fact => part(fact.querySelector('.weather-daily__label').textContent, fact)),
                                ],
                                range: box(day.querySelector('.weather-daily__range')),
                                bar: bar ? box(bar) : null,
                            };
                        }),
                    };
                }),
            };
        }
        """;

    private static async Task<string> RenderAsync()
    {
        await using var ui = new BunitContext();
        var cards = Cases.Select(c => $"""<div data-case="{c.Case}">{ui.Render<WeatherForecastView>(parameters => parameters
            .Add(p => p.Context, new PaneViewContext([], null, default, default))
            .Add(p => p.Model, new WeatherForecastControl(new(Pacific, [], c.Days), Now, false, c.Unit) { Now = Now })).Markup}</div>""");
        // The 30 px inset matches the dashboard shell around a pane card on a phone.
        return PaneLayoutPage.Html($"""<main style="padding: 0 30px">{string.Concat(cards)}</main>""");
    }

    private static DailyForecast Day(int date, double high, double low, WeatherCondition condition, double chance) =>
        new(new(2026, 12, date), high, low, chance, 15, 35, Now.AddDays(date - 22).AddMinutes(-30), Now.AddDays(date - 22).AddHours(8.5))
        {
            Condition = condition,
        };

    private static bool Overlap(Box a, Box b) => a.Left < b.Right - 0.5 && b.Left < a.Right - 0.5 && a.Top < b.Bottom - 0.5 && b.Top < a.Bottom - 0.5;

    private static bool Inside(Box inner, Box outer) =>
        inner.Left >= outer.Left - 0.5 && inner.Right <= outer.Right + 0.5 && inner.Top >= outer.Top - 0.5 && inner.Bottom <= outer.Bottom + 0.5;

    private sealed record Box(double Left, double Top, double Right, double Bottom)
    {
        public double Width => Right - Left;
        public double Height => Bottom - Top;
    }

    private sealed record Part(string Name, Box Box);

    private sealed record DayLayout(string Name, Part[] Parts, Box Range, Box? Bar);

    private sealed record Card(string Case, Box Box, double ScrollWidth, double ClientWidth, DayLayout[] Days);

    private sealed record Layout(double PageWidth, Card[] Cards);
}
