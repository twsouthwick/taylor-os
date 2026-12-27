using AngleSharp.Dom;
using Bunit;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using Xunit;
using WeatherCondition = TayOs.Weather.WeatherCondition;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherDailyOutlookTests
{
    private static readonly DateTimeOffset Now = WeatherFakes.Now;

    /// <summary>Seven days from today in Portland, Oregon, coolest on Thursday and warmest on Saturday.</summary>
    public static readonly DailyForecast[] Week =
    [
        Day(22, 12, 4, WeatherCondition.Rain, 60),
        Day(23, 9, 2, WeatherCondition.Showers, 40),
        Day(24, 6, -3, WeatherCondition.Snow, 80),
        Day(25, 8, 0, WeatherCondition.Cloudy, 10),
        Day(26, 18, 7, WeatherCondition.Clear, 0),
        Day(27, 14, 6, WeatherCondition.PartlyCloudy, 20),
        Day(28, 11, 5, WeatherCondition.Fog, 30),
    ];

    [Fact]
    public async Task ShowsEachDayAsARowWithEveryValueInReadingOrder()
    {
        await using var context = new BunitContext();
        var outlook = Render(context, Week.Reverse().ToArray());

        var rows = DayRows(outlook.Find(".weather-daily"));
        Assert.Equal(7, rows.Length);
        Assert.Equal(["Today, Tue 22 Dec", "Rain", "Precipitation chance 60 %", "Low 4 °C", "High 12 °C"], rows[0]);
        Assert.Equal(["Wed 23 Dec", "Thu 24 Dec", "Fri 25 Dec", "Sat 26 Dec", "Sun 27 Dec", "Mon 28 Dec"], rows[1..].Select(row => row[0]));
        Assert.Equal("Today", outlook.Find(".weather-daily__name time").TextContent);
        Assert.Equal("2026-12-22", outlook.Find(".weather-daily__name time").GetAttribute("datetime"));
        Assert.Equal("date", outlook.Find(".weather-daily__day").GetAttribute("aria-current"));
        Assert.Single(outlook.FindAll("[aria-current]"));
        Assert.Equal("weather-daily-title", outlook.Find(".weather-daily").GetAttribute("aria-labelledby"));
        Assert.Equal("list", outlook.Find(".weather-daily").GetAttribute("role"));
        Assert.All(outlook.FindAll(".weather-daily__range"), range => Assert.Equal("true", range.GetAttribute("aria-hidden")));
    }

    [Fact]
    public async Task BarsShareTheWeeksScaleAndTheirColourFollowsTemperature()
    {
        await using var context = new BunitContext();
        var outlook = Render(context, Week);

        // The week runs from -3 °C (Thursday's low) to 18 °C (Saturday's high).
        var bars = Bars(outlook);
        Assert.Equal(("33.3%", "71.4%"), (bars[0]["--weather-start"], bars[0]["--weather-end"]));
        Assert.Equal(("0%", "42.9%"), (bars[2]["--weather-start"], bars[2]["--weather-end"]));
        Assert.Equal(("47.6%", "100%"), (bars[4]["--weather-start"], bars[4]["--weather-end"]));
        Assert.Equal("hsl(210 70% 48%)", bars[2]["--weather-low"]);
        Assert.Equal("hsl(66 70% 48%)", bars[4]["--weather-high"]);
        Assert.Equal("High 18 °C", DayRows(outlook.Find(".weather-daily"))[4][4]);
    }

    [Fact]
    public async Task DetailsAreOnDemandAndShowValuesTheSameEveryDayOnce()
    {
        await using var context = new BunitContext();
        var days = Week.Select((day, index) => day with { WindSpeed = 10 + index, Sunset = day.Sunset!.Value.AddMinutes(index) }).ToArray();
        var outlook = Render(context, days);

        var details = outlook.Find("details.weather-daily__more");
        Assert.Null(details.GetAttribute("open"));
        Assert.Equal("Wind, sunrise and sunset", details.QuerySelector("summary")!.TextContent);
        Assert.Equal(["Gusts, every day 35 km/h", "Sunrise, every day 07:30"], Shared(outlook));
        var region = outlook.Find(".weather-daily__table");
        Assert.Equal(("region", "0"), (region.GetAttribute("role"), region.GetAttribute("tabindex")));
        Assert.Equal("Wind, sunrise and sunset by day", region.GetAttribute("aria-label"));
        Assert.Equal(["Day", "Wind", "Sunset"], outlook.FindAll(".weather-daily__details thead th").Select(th => th.TextContent));
        var rows = outlook.FindAll(".weather-daily__details tbody tr").Select(row => row.Children.Select(cell => cell.TextContent).ToArray()).ToArray();
        Assert.Equal(7, rows.Length);
        Assert.Equal(["Today", "10 km/h", "16:30"], rows[0]);
        Assert.Equal(["Wed 23 Dec", "11 km/h", "16:31"], rows[1]);
    }

    [Fact]
    public async Task AWeekWithTheSameDetailsEveryDayHasNoTable()
    {
        await using var context = new BunitContext();
        var outlook = Render(context, Week);

        Assert.Equal(["Wind, every day 15 km/h", "Gusts, every day 35 km/h", "Sunrise, every day 07:30", "Sunset, every day 16:30"],
            Shared(outlook));
        Assert.Empty(outlook.FindAll(".weather-daily__details"));
    }

    [Fact]
    public async Task ShowsMissingValuesAsUnavailableAndNoBarWithoutBothTemperatures()
    {
        await using var context = new BunitContext();
        DailyForecast[] days =
        [
            new(new(2026, 12, 22), null, 4, null, null, null, null, null),
            new(new(2026, 12, 23), 9, 2, 40, 10, 25, null, null) { Condition = WeatherCondition.Cloudy },
            new(new(2026, 12, 24), null, null, null, null, null, null, null),
        ];
        var outlook = Render(context, days, today: false);

        var rows = DayRows(outlook.Find(".weather-daily"));
        Assert.Equal(["Tue 22 Dec", "Condition unavailable", "Precipitation chance Unavailable", "Low 4 °C", "High Unavailable"], rows[0]);
        Assert.Equal(["Sunrise, every day Unavailable", "Sunset, every day Unavailable"], Shared(outlook));
        Assert.Equal(["Tue 22 Dec", "Unavailable", "Unavailable"],
            outlook.FindAll(".weather-daily__details tbody tr")[0].Children.Select(cell => cell.TextContent));
        Assert.Equal(["Low Unavailable", "High Unavailable"], rows[2][3..5]);
        Assert.Empty(outlook.FindAll("[aria-current]"));
        var ranges = outlook.FindAll(".weather-daily__range");
        Assert.Equal([false, true, false], ranges.Select(range => range.QuerySelector(".weather-daily__bar") is not null));
        Assert.Contains("weather-daily--unavailable", outlook.Find(".weather-daily__high").ClassName);
    }

    [Fact]
    public async Task AnEmptyOutlookSaysItIsUnavailable()
    {
        await using var context = new BunitContext();
        var outlook = Render(context, []);

        Assert.Equal("The 7-day outlook is unavailable.", outlook.Find("[data-state=weather-daily-unavailable]").TextContent);
        Assert.Empty(outlook.FindAll(".weather-daily"));
    }

    [Fact]
    public async Task AUniformWeekCentresTheSameShortBarOnEveryDay()
    {
        await using var context = new BunitContext();
        var outlook = Render(context, Week.Select(day => day with { High = 10, Low = 10 }).ToArray(), TemperatureUnit.Fahrenheit);

        Assert.All(Bars(outlook), bar => Assert.Equal(("50%", "50%"), (bar["--weather-start"], bar["--weather-end"])));
        Assert.All(DayRows(outlook.Find(".weather-daily")), row => Assert.Equal(["Low 50 °F", "High 50 °F"], row[3..5]));
    }

    /// <summary>
    /// Each day row of the 7-day outlook in <paramref name="root"/> as its name, condition, precipitation chance, low and
    /// high, as a screen reader reads them.
    /// </summary>
    public static string[][] DayRows(IParentNode root) => root.QuerySelectorAll(".weather-daily__day").Select(day => day
        .QuerySelectorAll(".weather-daily__name, .weather-condition > span, .weather-daily__precipitation > span, .weather-daily__low, .weather-daily__high")
        .Select(part => string.Join(' ', part.TextContent.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)).Replace(" ,", ","))
        .ToArray()).ToArray();

    private static string[] Shared(IRenderedComponent<WeatherDailyOutlook> outlook) =>
        [.. outlook.FindAll(".weather-daily__shared > div").Select(detail => string.Join(' ', detail.TextContent.Split(' ', StringSplitOptions.RemoveEmptyEntries)))];

    private static Dictionary<string, string>[] Bars(IRenderedComponent<WeatherDailyOutlook> outlook) => outlook.FindAll(".weather-daily__bar")
        .Select(bar => bar.GetAttribute("style")!.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(declaration => declaration.Split(':', 2, StringSplitOptions.TrimEntries))
            .ToDictionary(pair => pair[0], pair => pair[1]))
        .ToArray();

    private static DailyForecast Day(int date, double high, double low, WeatherCondition condition, double chance) =>
        new(new(2026, 12, date), high, low, chance, 15, 35, Now.AddDays(date - 22).AddMinutes(-30), Now.AddDays(date - 22).AddHours(8.5))
        {
            Condition = condition,
        };

    private static IRenderedComponent<WeatherDailyOutlook> Render(BunitContext context, DailyForecast[] days,
        TemperatureUnit unit = TemperatureUnit.Celsius, bool today = true) =>
        context.Render<WeatherDailyOutlook>(parameters => parameters
            .Add(p => p.Days, days)
            .Add(p => p.Zone, WeatherFakes.Pacific)
            .Add(p => p.Unit, unit)
            .Add(p => p.Now, today ? Now : null)
            .Add(p => p.HeadingId, "weather-daily-title"));
}
