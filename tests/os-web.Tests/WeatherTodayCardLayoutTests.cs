using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Playwright;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using WeatherCondition = TayOs.Weather.WeatherCondition;

namespace TayOs.Tests;

/// <summary>
/// Lays out Today's weather card in Chromium with the app's styles, in a column as wide as Today's side region, for a full
/// forecast with an alert, missing values and no default place. It checks that every part stays inside the card, that the
/// next hours never scroll vertically (and scroll sideways on a phone), and that the page doesn't overflow.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class WeatherTodayCardLayoutTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private static readonly WeatherLocation Oregon = new(1, "Portland", "Oregon", "United States", 45.52, -122.68);
    private static readonly WeatherCondition[] Skies = Enum.GetValues<WeatherCondition>();
    private static readonly DailyForecast[] Days = [new(new(2026, 12, 22), 12, 4, 60, 15, 35, null, null)];

    private static readonly (string Case, SavedWeatherPlace? Place, WeatherReport Report, WeatherAlert[] Alerts)[] Cases =
    [
        ("full", new(Oregon, "Home", true), Report(new(Now.AddMinutes(-20), -12, -15, 8, 91, 0) { Condition = WeatherCondition.FreezingDrizzle, IsDay = false },
            Enumerable.Range(0, 12).Select(index => new HourlyForecast(Now.AddHours(index), -12 + index, 100 - index, 8, 20)
            {
                Condition = Skies[(index + 3) % Skies.Length], IsDay = index > 6,
            })),
            [new("alert", "Winter Storm Warning with heavy freezing rain", AlertSeverity.Severe, "Headline", "Multnomah County", Now.AddHours(-1),
                Now.AddHours(10), null, "NWS Portland OR", new("https://www.weather.gov/pqr/"), "Ice.", "Avoid travel.")]),
        ("missing", new(Oregon, null, true), Report(new(Now.AddMinutes(-20), null, null, null, null, null),
            Enumerable.Range(0, 8).Select(index => new HourlyForecast(Now.AddHours(index), null, null, null, null))), []),
        ("no-default", null, Report(new(Now, 1, 1, 1, 1, 1), []), []),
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
    public async Task TheCardFitsTodaysSideRegionAndItsHoursScrollSidewaysOnly(int width)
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
            Assert.True(card.Box.Right <= card.Column.Right + 0.5, $"{card.Case}: the card leaves Today's side region at {width} px.");
            Assert.All(card.Outside, name => Assert.Fail($"{card.Case}: {name} leaves the card at {width} px."));
            Assert.All(card.Overflowing, name => Assert.Fail($"{card.Case}: {name} overflows its hour at {width} px."));
            if (card.Case == "no-default")
                continue;
            Assert.Equal("hidden", card.OverflowY);
            Assert.True(card.ScrollHeight <= card.ClientHeight, $"{card.Case}: the hours scroll vertically at {width} px.");
            Assert.False(Overlap(card.Sky, card.Temperature), $"{card.Case}: the sky and temperature overlap at {width} px.");
        }
        if (width == 375)
            Assert.True(layout.Cards[0].ScrollWidth > layout.Cards[0].ClientWidth, "The next hours don't scroll sideways on a phone.");
    }

    private const string Measure = """
        () => {
            const box = element => { const r = element.getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom }; };
            const inside = (inner, outer) => inner.left >= outer.left - 0.5 && inner.right <= outer.right + 0.5;
            return {
                pageWidth: document.documentElement.scrollWidth,
                cards: [...document.querySelectorAll('[data-case]')].map(wrapper => {
                    const card = wrapper.querySelector('.weather-today');
                    const outer = card.getBoundingClientRect();
                    const outside = [...card.querySelectorAll(':scope > *, .weather-today__now > *, .weather-today__alert, .weather-hourly')]
                        .filter(part => !inside(part.getBoundingClientRect(), outer) || part.scrollWidth > part.clientWidth + 1 && !part.matches('.weather-hourly'))
                        .map(part => part.className || part.tagName);
                    const overflowing = [];
                    for (const cell of card.querySelectorAll('.weather-hourly__hour')) {
                        const hour = cell.getBoundingClientRect();
                        for (const part of cell.querySelectorAll(':scope > :not(.visually-hidden), .weather-hourly__marks > :not(.visually-hidden)')) {
                            if (!inside(part.getBoundingClientRect(), hour) || part.scrollWidth > part.clientWidth + 1)
                                overflowing.push(`${part.className} in ${cell.querySelector('time').textContent}`);
                        }
                        // A value split across lines, such as "Unavailabl|e", doesn't overflow but is broken.
                        for (const value of cell.querySelectorAll('.weather-hourly__temperature, .weather-hourly__precipitation > span:last-child')) {
                            const range = document.createRange();
                            range.selectNodeContents(value);
                            const lines = new Set([...range.getClientRects()].filter(r => r.width > 1).map(r => Math.round(r.top)));
                            if (lines.size > 1)
                                overflowing.push(`${value.className || 'precipitation'} wraps in ${cell.querySelector('time').textContent}`);
                        }
                    }
                    const region = card.querySelector('.weather-hourly');
                    const sky = card.querySelector('.weather-today__sky');
                    const temperature = card.querySelector('.weather-today__temperature');
                    return {
                        case: wrapper.dataset.case,
                        column: box(wrapper),
                        box: box(card),
                        outside,
                        overflowing,
                        sky: sky ? box(sky) : null,
                        temperature: temperature ? box(temperature) : null,
                        overflowY: region ? getComputedStyle(region).overflowY : null,
                        scrollWidth: region?.scrollWidth ?? 0,
                        clientWidth: region?.clientWidth ?? 0,
                        scrollHeight: region?.scrollHeight ?? 0,
                        clientHeight: region?.clientHeight ?? 0,
                    };
                }),
            };
        }
        """;

    private static WeatherReport Report(CurrentWeather current, IEnumerable<HourlyForecast> hours) =>
        new(Now, current, new(Pacific, hours.ToArray(), Days));

    private static async Task<string> RenderAsync()
    {
        var cards = new List<string>();
        foreach (var (name, place, report, alerts) in Cases)
        {
            var inputs = Substitute.For<IWeatherPaneInputs>();
            inputs.ListAsync(default).ReturnsForAnyArgs(place is null ? [new(Oregon, null, false)] : [place]);
            inputs.ReadLatestAsync(default!, default).ReturnsForAnyArgs(PlaceReadings.None);
            inputs.ReadWeatherAsync(default!, default).ReturnsForAnyArgs(report);
            inputs.ReadAlertsAsync(default!, default).ReturnsForAnyArgs(new AlertReport(Now, AlertCoverage.Covered, alerts));
            await using var ui = new BunitContext();
            var owner = Guid.NewGuid();
            ui.CascadeUser(owner, new NoChanges()).Features.Set(inputs);
            ui.Services.AddLogging().AddSingleton<TimeProvider>(new FakeTimeProvider(Now.AddMinutes(10)))
                .AddSingleton(Substitute.For<IPaneFailures>())
                .AddBrowserLocalePreferences()
                .AddSingleton(new PaneRoutes([new WeatherPaneView()]));
            var card = ui.Render<WeatherTodayCard>(parameters => parameters
                .Add(p => p.Context, new PaneViewContext([], null, default, default, OwnerId: owner)));
            card.WaitForAssertion(() => Assert.NotEmpty(card.FindAll(".weather-today__place, [data-state=weather-today-no-default]")));
            cards.Add($"""<div class="side" data-case="{name}">{card.Markup}</div>""");
        }
        // The 30 px inset and overflow-wrap match the dashboard shell on a phone; wider screens put Today's side region in the narrower of
        // the overview's two columns.
        return PaneLayoutPage.Html($$"""
            <style>
                .overview { padding: 0 30px; overflow-wrap: anywhere; display: flex; flex-direction: column; gap: 1rem; }
                @media (min-width: 56.001rem) {
                    .overview { display: grid; grid-template-columns: minmax(0, 5fr) minmax(0, 6fr); column-gap: 1rem; }
                    .side { grid-column: 1; }
                }
            </style>
            <main class="overview">{{string.Concat(cards)}}</main>
            """);
    }

    private static bool Overlap(Box? a, Box? b) =>
        a is not null && b is not null && a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    private sealed class NoChanges : IOwnerChanges
    {
        public IChangeToken Watch(ChangeTopic topic) => NullChangeToken.Singleton;
    }

    private sealed record Box(double Left, double Top, double Right, double Bottom);

    private sealed record Card(string Case, Box Column, Box Box, string[] Outside, string[] Overflowing, Box? Sky, Box? Temperature,
        string? OverflowY, double ScrollWidth, double ClientWidth, double ScrollHeight, double ClientHeight);

    private sealed record Layout(double PageWidth, Card[] Cards);
}
