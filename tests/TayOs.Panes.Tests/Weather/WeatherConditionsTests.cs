using AngleSharp.Dom;
using Bunit;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using WeatherCondition = TayOs.Weather.WeatherCondition;
using Xunit;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherConditionsTests
{
    private static readonly CurrentWeather Full = WeatherFakes.Estimate with { FeelsLike = 7.4, Condition = WeatherCondition.Rain, IsDay = true };
    private static readonly DailyForecast Today = WeatherFakes.Forecast.Days[0];

    [Fact]
    public async Task LeadsWithTheSkyAndALargeTemperatureThenLabelledSecondaryFacts()
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var card = Render(context, new("Home", Full, false) { TimeZone = WeatherFakes.Pacific, Today = Today });

        // Assert
        var hero = card.Find(".weather-conditions__hero");
        Assert.Equal("Rain", hero.QuerySelector(".weather-conditions__sky .weather-condition > span")!.TextContent);
        Assert.Equal("true", hero.QuerySelector(".weather-conditions__sky svg")!.GetAttribute("aria-hidden"));
        Assert.Equal([("Temperature", "10 °C"), ("Feels like", "7.4 °C"), ("High", "12 °C"), ("Low", "4 °C")],
            Readings(hero));
        Assert.Equal([("Wind", "8 km/h"), ("Humidity", "91 %"), ("Precipitation", "0 mm")],
            Readings(card.Find(".weather-conditions__facts")));
        Assert.Contains("As of 07:15", card.Find(".weather-conditions__source").TextContent);
        Assert.DoesNotContain("Stale", card.Markup);
    }

    [Fact]
    public async Task AMissingConditionShowsAsUnavailable()
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var card = Render(context, new("Home", Full with { Condition = null, IsDay = null }, false) { Today = Today });

        // Assert
        Assert.Equal("Condition unavailable", card.Find(".weather-conditions__sky .weather-condition > span").TextContent);
        Assert.Equal("10 °C", card.Find(".weather-conditions__now dd").TextContent);
    }

    [Fact]
    public async Task MissingReadingsShowAsUnavailableInPlace()
    {
        // Arrange
        await using var context = new BunitContext();
        var missing = new CurrentWeather(WeatherFakes.Now, null, null, null, null, null) { Condition = WeatherCondition.Cloudy };

        // Act
        var card = Render(context, new("Home", missing, false) { Today = Today with { High = null } });

        // Assert
        Assert.Equal([("Temperature", "Unavailable"), ("Feels like", "Unavailable"), ("High", "Unavailable"), ("Low", "4 °C")],
            Readings(card.Find(".weather-conditions__hero")));
        Assert.Contains("weather-conditions__now--unavailable", card.Find(".weather-conditions__now").ClassName);
        Assert.Equal([("Wind", "Unavailable"), ("Humidity", "Unavailable"), ("Precipitation", "Unavailable")],
            Readings(card.Find(".weather-conditions__facts")));
    }

    [Fact]
    public async Task HighAndLowWaitForTheForecast()
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var card = Render(context, new("Home", Full, false));

        // Assert
        Assert.Equal(["Temperature", "Feels like"], Readings(card.Find(".weather-conditions__hero")).Select(r => r.Label));
    }

    [Fact]
    public async Task AStaleReadingKeepsItsAsOfTimeAndStaleMarker()
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var card = Render(context, new("Home", Full, true) { TimeZone = WeatherFakes.Pacific, Today = Today });

        // Assert
        var source = card.Find(".weather-conditions__source");
        Assert.Contains("As of 07:15", source.TextContent);
        Assert.Equal(Full.ModelTime.ToString("O"), source.QuerySelector("time")!.GetAttribute("datetime"));
        Assert.Contains("Stale", source.TextContent);
        Assert.Equal("10 °C", card.Find(".weather-conditions__now dd").TextContent);
    }

    [Fact]
    public async Task ShowsHighAndLowInTheOwnersUnit()
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var card = Render(context, new("Home", Full, false) { Unit = TemperatureUnit.Fahrenheit, Today = Today });

        // Assert
        Assert.Equal(["50 °F", "45.3 °F", "54 °F", "39 °F"], Readings(card.Find(".weather-conditions__hero")).Select(r => r.Value));
    }

    private static IRenderedComponent<WeatherConditions> Render(BunitContext context, WeatherConditionsControl model) =>
        context.Render<WeatherConditions>(parameters => parameters
            .Add(p => p.Context, new PaneViewContext([], null, default, default))
            .Add(p => p.Model, model));

    private static (string Label, string Value)[] Readings(IElement list) =>
        list.QuerySelectorAll("dl > div").Select(item =>
            (item.QuerySelector("dt")!.TextContent.Trim(), item.QuerySelector("dd")!.TextContent.Trim())).ToArray();
}
