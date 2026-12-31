using Bunit;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using WeatherCondition = TayOs.Weather.WeatherCondition;
using Xunit;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherHourlyStripTests
{
    private static readonly DateTimeOffset Start = WeatherFakes.Now;

    [Fact]
    public async Task FortyEightHoursShowEveryValueMarkEachDayAndHighlightTheCurrentHour()
    {
        // Arrange
        await using var context = new BunitContext();
        var hours = Enumerable.Range(0, 48).Select(index => new HourlyForecast(Start.AddHours(index), index - 5, index * 2, 10 + index, 20 + index)
        {
            Condition = WeatherCondition.Rain, IsDay = true,
        }).ToArray();

        // Act
        var strip = Render(context, hours, now: Start.AddHours(5.5));

        // Assert
        var region = strip.Find("[role=region]");
        Assert.Equal("0", region.GetAttribute("tabindex"));
        Assert.Equal("weather-hourly-title", region.GetAttribute("aria-labelledby"));
        Assert.Contains("Scroll sideways", strip.Find(".weather-hourly__hint").TextContent);
        var cells = WeatherFakes.HourCells(strip.Find(".weather-hourly"));
        Assert.Equal(48, cells.Length);
        Assert.Equal(["Tue 22 Dec", "08:00", "Rain", "Temperature -5 °C", "Precipitation chance 0 %", "Wind 10 km/h", "Gusts 20 km/h"], cells[0]);
        Assert.Equal(["Thu 24 Dec", "07:00", "Rain", "Temperature 42 °C", "Precipitation chance 94 %", "Wind 57 km/h", "Gusts 67 km/h"], cells[47]);

        var dayStarts = strip.FindAll(".weather-hourly__hour");
        Assert.Equal([0, 16, 40], dayStarts.Select((cell, index) => (cell, index))
            .Where(pair => pair.cell.ClassList.Contains("weather-hourly__hour--day-start")).Select(pair => pair.index));
        Assert.Equal(["Tue 22 Dec", "Wed 23 Dec", "Thu 24 Dec"], strip.FindAll(".weather-hourly__day").Select(day => day.TextContent));

        var current = Assert.Single(strip.FindAll("[aria-current=time]"));
        Assert.Same(dayStarts[5], current);
        Assert.Equal("Now", current.QuerySelector(".weather-hourly__now")!.TextContent);
        Assert.Equal("width: 20%", dayStarts[10].QuerySelector(".weather-hourly__bar > span")!.GetAttribute("style"));
    }

    [Fact]
    public async Task DaylightSavingStartKeepsPlaceTimesInOrder()
    {
        // Arrange
        await using var context = new BunitContext();
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var midnight = new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero);
        HourlyForecast Hour(int offset) => new(midnight.AddHours(offset), 1, 10, 5, 8);

        // Act
        var strip = Render(context, [Hour(3), Hour(0), Hour(2), Hour(1)], eastern);

        // Assert
        Assert.Equal(["00:00", "01:00", "03:00", "04:00"], WeatherFakes.HourCells(strip.Find(".weather-hourly")).Select(cell => cell[1]));
        Assert.Equal(["Sun 8 Mar"], strip.FindAll(".weather-hourly__day").Select(day => day.TextContent));
        Assert.Empty(strip.FindAll("[aria-current]"));
    }

    [Fact]
    public async Task MissingValuesShowAsUnavailable()
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var strip = Render(context, [new(Start, null, null, null, null)], unit: TemperatureUnit.Fahrenheit);

        // Assert
        Assert.Equal([["Tue 22 Dec", "08:00", "Condition unavailable", "Temperature Unavailable", "Precipitation chance Unavailable",
            "Wind Unavailable", "Gusts Unavailable"]], WeatherFakes.HourCells(strip.Find(".weather-hourly")));
        Assert.Equal("width: 0%", strip.Find(".weather-hourly__bar > span").GetAttribute("style"));
    }

    [Fact]
    public async Task AnEmptyForecastSaysTheHourlyForecastIsUnavailable()
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var strip = Render(context, []);

        // Assert
        Assert.Equal("The hourly forecast is unavailable.", strip.Find("[data-state=weather-hourly-unavailable]").TextContent);
        Assert.Empty(strip.FindAll(".weather-hourly"));
    }

    private static IRenderedComponent<WeatherHourlyStrip> Render(BunitContext context, HourlyForecast[] hours, TimeZoneInfo? zone = null,
        DateTimeOffset? now = null, TemperatureUnit unit = TemperatureUnit.Celsius) => context.Render<WeatherHourlyStrip>(parameters => parameters
        .Add(p => p.Hours, hours)
        .Add(p => p.Zone, zone ?? WeatherFakes.Pacific)
        .Add(p => p.Unit, unit)
        .Add(p => p.Now, now)
        .Add(p => p.HeadingId, "weather-hourly-title"));
}
