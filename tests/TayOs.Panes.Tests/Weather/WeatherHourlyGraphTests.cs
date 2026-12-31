using Bunit;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using WeatherCondition = TayOs.Weather.WeatherCondition;
using Xunit;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherHourlyGraphTests
{
    private static readonly DateTimeOffset Start = WeatherFakes.Now;

    [Fact]
    public async Task FortyEightHoursAreReadInOrderWithEachDayMarkedAndTheCurrentHourHighlighted()
    {
        // Arrange
        await using var context = new BunitContext();
        var hours = Enumerable.Range(0, 48).Select(index => new HourlyForecast(Start.AddHours(index), index - 5, index * 2, 10 + index, 20 + index)
        {
            Condition = WeatherCondition.Rain, IsDay = true,
        }).ToArray();

        // Act
        var graph = Render(context, hours.Reverse().ToArray(), now: Start.AddHours(5.5));

        // Assert
        var region = graph.Find("[role=region]");
        Assert.Equal(("0", "weather-hourly-title"), (region.GetAttribute("tabindex"), region.GetAttribute("aria-labelledby")));
        var cells = WeatherFakes.GraphHours(graph.Find(".weather-graph"));
        Assert.Equal(48, cells.Length);
        Assert.Equal(["Tue 22 Dec", "08:00", "Rain", "Temperature -5 °C", "Precipitation chance 0 %", "Wind 10 km/h", "Gusts 20 km/h"], cells[0]);
        Assert.Equal(["Thu 24 Dec", "07:00", "Rain", "Temperature 42 °C", "Precipitation chance 94 %", "Wind 57 km/h", "Gusts 67 km/h"], cells[47]);

        var hourCells = graph.FindAll(".weather-graph__hour");
        Assert.Equal([0, 16, 40], hourCells.Select((cell, index) => (cell, index))
            .Where(pair => pair.cell.ClassList.Contains("weather-graph__hour--day-start")).Select(pair => pair.index));
        Assert.Equal(["Tue 22 Dec", "Wed 23 Dec", "Thu 24 Dec"], graph.FindAll(".weather-graph__day").Select(day => day.TextContent));

        var current = Assert.Single(graph.FindAll("[aria-current=time]"));
        Assert.Same(hourCells[5], current);
        Assert.Equal("Now", current.QuerySelector(".weather-graph__now")!.TextContent);
        Assert.Contains("weather-graph__hour--now", current.ClassName);
    }

    [Fact]
    public async Task TheLineBarsAndLabelsDrawTheValuesOnTheDaysScale()
    {
        // Arrange
        await using var context = new BunitContext();
        // 08:00 to 13:00 in Portland: 0 °C rising to 10 °C, with a rising precipitation chance.
        var hours = Enumerable.Range(0, 6).Select(index => new HourlyForecast(Start.AddHours(index), index * 2, index * 20, 5, 10)
        {
            Condition = WeatherCondition.Cloudy, IsDay = true,
        }).ToArray();

        // Act
        var graph = Render(context, hours, unit: TemperatureUnit.Fahrenheit);

        // Assert
        Assert.Equal("0 0 6 100", graph.Find("svg.weather-graph__line").GetAttribute("viewBox"));
        Assert.Equal("true", graph.Find("svg.weather-graph__line").GetAttribute("aria-hidden"));
        Assert.Equal("0.5,75 1.5,65 2.5,55 3.5,45 4.5,35 5.5,25", Assert.Single(graph.FindAll("polyline")).GetAttribute("points"));
        Assert.Equal(["height: 0%", "height: 20%", "height: 40%", "height: 60%", "height: 80%", "height: 100%"],
            graph.FindAll(".weather-graph__bar").Select(bar => bar.GetAttribute("style")));

        // Clock times on the hour divisible by three carry visible labels; the rest are only read.
        Assert.Equal(["09:00", "12:00"], graph.FindAll(".weather-graph__hour > time:not(.visually-hidden)").Select(time => time.TextContent));
        Assert.Equal(["Temperature 36 °F", "Temperature 46 °F"],
            graph.FindAll(".weather-graph__temperature:not(.visually-hidden)").Select(label => label.TextContent));
        Assert.Equal(["Precipitation chance 20 %", "Precipitation chance 80 %"],
            graph.FindAll(".weather-graph__chance:not(.visually-hidden)").Select(label => label.TextContent));
        Assert.Equal(["top: 65%", "top: 35%"], graph.FindAll(".weather-graph__point").Select(point => point.GetAttribute("style")));
        Assert.Contains("Precipitation chance", graph.Find(".weather-graph__legend").TextContent);
    }

    [Fact]
    public async Task MissingValuesBreakTheLineAndAreReadAsUnavailable()
    {
        // Arrange
        await using var context = new BunitContext();
        HourlyForecast Hour(int offset, double? temperature) => new(Start.AddHours(offset), temperature, null, null, null);

        // Act
        var graph = Render(context, [Hour(0, 4), Hour(1, 6), Hour(2, null), Hour(3, 5), Hour(4, 8), Hour(5, 7)]);

        // Assert
        Assert.Equal(["0.5,75 1.5,50", "3.5,62.5 4.5,25 5.5,37.5"], graph.FindAll("polyline").Select(line => line.GetAttribute("points")));
        Assert.Empty(graph.FindAll(".weather-graph__bar"));
        Assert.Equal(["Tue 22 Dec", "10:00", "Condition unavailable", "Temperature Unavailable", "Precipitation chance Unavailable",
            "Wind Unavailable", "Gusts Unavailable"], WeatherFakes.GraphHours(graph.Find(".weather-graph"))[2]);
        Assert.Contains("visually-hidden", graph.FindAll(".weather-graph__temperature")[2].ClassName);
        Assert.Empty(graph.FindAll(".weather-graph__chance:not(.visually-hidden)"));
    }

    [Fact]
    public async Task AnIsolatedTemperatureIsStillDrawnAsAPoint()
    {
        // Arrange
        await using var context = new BunitContext();
        HourlyForecast Hour(int offset, double? temperature) => new(Start.AddHours(offset), temperature, null, null, null);

        // 08:00, 10:00 and 11:00 aren't labelled, and 10:00 has no neighbour to draw a line to.
        HourlyForecast[] hours = [Hour(0, null), Hour(2, 4), Hour(3, null)];

        // Act
        var graph = Render(context, hours, now: Start);

        // Assert
        Assert.Empty(graph.FindAll("polyline"));
        Assert.Equal(["top: 50%"], graph.FindAll(".weather-graph__point").Select(point => point.GetAttribute("style")));
        Assert.Single(graph.FindAll(".weather-graph__hour")[1].QuerySelectorAll(".weather-graph__point"));
    }

    [Fact]
    public async Task EachDaysLabelIsLimitedToItsHoursAndNamedInFull()
    {
        // Arrange
        await using var context = new BunitContext();
        // 23:00 on Tuesday, then Wednesday.
        var hours = Enumerable.Range(0, 4).Select(index => new HourlyForecast(Start.AddHours(15 + index), 1, null, null, null)).ToArray();

        // Act
        var graph = Render(context, hours);

        // Assert
        Assert.Equal([("Tue 22 Dec", "--weather-span: 1"), ("Wed 23 Dec", "--weather-span: 3")],
            graph.FindAll(".weather-graph__day").Select(day => (day.GetAttribute("title")!, day.GetAttribute("style")!)));
    }

    [Fact]
    public async Task DaylightSavingStartKeepsPlaceTimesInOrderAndAnEvenTemperatureCentresTheLine()
    {
        // Arrange
        await using var context = new BunitContext();
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var midnight = new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero);
        HourlyForecast Hour(int offset) => new(midnight.AddHours(offset), 1, 10, 5, 8);

        // Act
        var graph = Render(context, [Hour(3), Hour(0), Hour(2), Hour(1)], eastern);

        // Assert
        Assert.Equal(["00:00", "01:00", "03:00", "04:00"], WeatherFakes.GraphHours(graph.Find(".weather-graph")).Select(cell => cell[1]));
        Assert.Equal(["Sun 8 Mar"], graph.FindAll(".weather-graph__day").Select(day => day.TextContent));
        Assert.Equal("0.5,50 1.5,50 2.5,50 3.5,50", graph.Find("polyline").GetAttribute("points"));
        Assert.Empty(graph.FindAll("[aria-current]"));
    }

    [Fact]
    public async Task AnEmptyForecastSaysTheHourlyForecastIsUnavailable()
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var graph = Render(context, []);

        // Assert
        Assert.Equal("The hourly forecast is unavailable.", graph.Find("[data-state=weather-hourly-unavailable]").TextContent);
        Assert.Empty(graph.FindAll(".weather-graph"));
    }

    private static IRenderedComponent<WeatherHourlyGraph> Render(BunitContext context, HourlyForecast[] hours, TimeZoneInfo? zone = null,
        DateTimeOffset? now = null, TemperatureUnit unit = TemperatureUnit.Celsius) => context.Render<WeatherHourlyGraph>(parameters => parameters
        .Add(p => p.Hours, hours)
        .Add(p => p.Zone, zone ?? WeatherFakes.Pacific)
        .Add(p => p.Unit, unit)
        .Add(p => p.Now, now)
        .Add(p => p.HeadingId, "weather-hourly-title"));
}
