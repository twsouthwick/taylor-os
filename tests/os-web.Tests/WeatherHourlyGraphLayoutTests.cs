using System.Text.Json;
using Bunit;
using Microsoft.Playwright;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using TayOs.Tests.Infrastructure;
using Xunit;
using WeatherCondition = TayOs.Weather.WeatherCondition;

namespace TayOs.Tests;

/// <summary>
/// Lays out Weather's hourly graph in Chromium with the app's styles for a full 48 hours, a daylight-saving change, missing
/// values and an empty forecast. It checks that the graph scrolls sideways (also from the keyboard) on narrower cards but
/// never vertically, fits a wide card, keeps its labels apart and inside the plot, and that the page doesn't overflow.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class WeatherHourlyGraphLayoutTests(ChromiumFixture chromium) : IClassFixture<ChromiumFixture>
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
        // Starting late in a day leaves its name one hour to fit in; starting just after midnight ends on the last day's first hour.
        ("late-start", Control(Pacific, Enumerable.Range(0, 48).Select(index => new HourlyForecast(Now.AddHours(15 + index), index % 9, 10, 10, 20)))),
        ("early-start", Control(Pacific, Enumerable.Range(0, 48).Select(index => new HourlyForecast(Now.AddHours(17 + index), index % 9, 10, 10, 20)))),
        ("daylight-saving", Control(Eastern, Enumerable.Range(0, 6).Select(index =>
            new HourlyForecast(new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero).AddHours(index), 4, 30, 12, 30)))),
        ("missing", Control(Pacific, Enumerable.Range(0, 12).Select(index => new HourlyForecast(Now.AddHours(index), null, null, null, null)),
            TemperatureUnit.Fahrenheit)),
        ("empty", Control(Pacific, [])),
    ];

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(768)]
    [InlineData(1280)]
    [InlineData(1920)]
    public async Task TheGraphScrollsSidewaysOnlyWhenNarrowAndKeepsItsLabelsApart(int width)
    {
        // Arrange
        var html = await RenderAsync();
        await using var context = await chromium.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = 1000 } });
        var page = await context.NewPageAsync();
        await page.RouteAsync("https://weather.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://weather.test/");

        // Act
        var layout = (await page.EvaluateAsync<JsonElement>(Measure)).Deserialize<Layout>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        // Assert
        Assert.True(layout.PageWidth <= width, $"The page is {layout.PageWidth} px wide at {width} px.");
        Assert.Equal(Cases.Select(c => c.Case), layout.Graphs.Select(graph => graph.Case));
        foreach (var graph in layout.Graphs.Where(graph => graph.Case != "empty"))
        {
            Assert.NotNull(graph.Region);
            Assert.True(graph.Region.Right <= graph.Card.Right + 0.5, $"{graph.Case}: the graph leaves its card at {width} px.");
            Assert.Equal("hidden", graph.OverflowY);
            Assert.True(graph.ScrollHeight <= graph.ClientHeight, $"{graph.Case}: the graph scrolls vertically at {width} px.");
            Assert.True(Math.Abs(graph.Line!.Width - graph.Hours!.Width) <= 0.5, $"{graph.Case}: the line doesn't span the hours at {width} px.");
            Assert.True(graph.ScrollWidth <= Math.Max(graph.ClientWidth, graph.Plot!.Width) + 0.5, $"{graph.Case}: labels widen the graph at {width} px.");
            foreach (var label in graph.Labels)
                Assert.True(label.Box.Top >= graph.Plot.Top - 0.5 && label.Box.Bottom <= graph.Plot.Bottom + 0.5
                    && label.Box.Left >= graph.Plot.Left - 0.5 && label.Box.Right <= graph.Plot.Right + 0.5,
                    $"{graph.Case}: {label.Name} leaves the graph at {width} px.");
            foreach (var (a, b) in graph.Labels.SelectMany((a, i) => graph.Labels.Skip(i + 1).Select(b => (a, b))))
                Assert.False(Overlap(a.Box, b.Box), $"{graph.Case}: {a.Name} and {b.Name} overlap at {width} px.");
        }
        Assert.True(layout.Graphs[^1].Empty, "The empty forecast isn't marked unavailable.");

        var full = layout.Graphs[0];
        Assert.Contains(full.Labels, label => label.Name.StartsWith("temperature", StringComparison.Ordinal));
        // A card at least 73.5rem wide, as at 1280 px with this page's inset, fits all 48 hours.
        if (width >= 1280)
        {
            Assert.All(layout.Graphs.Take(3), graph => Assert.True(graph.ScrollWidth <= graph.ClientWidth, $"{graph.Case}: the 48 hours scroll sideways at {width} px."));
            Assert.False(full.Hint, $"The scroll hint shows at {width} px.");
            return;
        }
        Assert.True(full.ScrollWidth > full.ClientWidth, $"The 48 hours don't scroll sideways at {width} px.");
        Assert.True(full.Hint, $"The scroll hint is hidden at {width} px.");
    }

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(768)]
    public async Task ANarrowGraphScrollsSidewaysFromTheKeyboard(int width)
    {
        // Arrange
        var html = await RenderAsync();
        await using var context = await chromium.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = 1000 } });
        var page = await context.NewPageAsync();
        await page.RouteAsync("https://weather.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://weather.test/");
        await page.FocusAsync("[data-case=full] .weather-graph__scroll");

        // Act
        await page.Keyboard.PressAsync("ArrowRight");

        // Assert
        await page.WaitForFunctionAsync("() => document.querySelector('[data-case=full] .weather-graph__scroll').scrollLeft > 0");
    }

    private const string Measure = """
        () => {
            const box = element => { const r = element.getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom }; };
            const visible = element => !element.classList.contains('visually-hidden');
            return {
                pageWidth: document.documentElement.scrollWidth,
                graphs: [...document.querySelectorAll('[data-case]')].map(wrapper => {
                    const region = wrapper.querySelector('.weather-graph__scroll');
                    const labels = [];
                    for (const cell of wrapper.querySelectorAll('.weather-graph__hour')) {
                        const time = cell.querySelector(':scope > time').textContent;
                        for (const [name, selector] of [['day', '.weather-graph__day'], ['now', '.weather-graph__now'], ['time', ':scope > time'],
                            ['temperature', '.weather-graph__temperature'], ['chance', '.weather-graph__chance']]) {
                            const element = cell.querySelector(selector);
                            if (element && visible(element))
                                labels.push({ name: `${name} at ${time}`, box: box(element) });
                        }
                    }
                    return {
                        case: wrapper.dataset.case,
                        card: box(wrapper.querySelector('.pane-card')),
                        region: region ? box(region) : null,
                        plot: region ? box(region.querySelector('.weather-graph__plot')) : null,
                        line: region ? box(region.querySelector('.weather-graph__line')) : null,
                        hours: region ? box(region.querySelector('.weather-graph__hours')) : null,
                        overflowY: region ? getComputedStyle(region).overflowY : null,
                        scrollWidth: region?.scrollWidth ?? 0,
                        clientWidth: region?.clientWidth ?? 0,
                        scrollHeight: region?.scrollHeight ?? 0,
                        clientHeight: region?.clientHeight ?? 0,
                        hint: !!wrapper.querySelector('.weather-graph__hint')?.getClientRects().length,
                        labels,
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

    private static bool Overlap(Box a, Box b) => a.Left < b.Right - 0.5 && b.Left < a.Right - 0.5 && a.Top < b.Bottom - 0.5 && b.Top < a.Bottom - 0.5;

    private sealed record Box(double Left, double Top, double Right, double Bottom)
    {
        public double Width => Right - Left;
    }

    private sealed record Label(string Name, Box Box);

    private sealed record Graph(string Case, Box Card, Box? Region, Box? Plot, Box? Line, Box? Hours, string? OverflowY, double ScrollWidth, double ClientWidth,
        double ScrollHeight, double ClientHeight, bool Hint, Label[] Labels, bool Empty);

    private sealed record Layout(double PageWidth, Graph[] Graphs);
}
