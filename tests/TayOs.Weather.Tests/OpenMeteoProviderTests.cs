using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Time.Testing;
using TayOs.Provider.OpenMeteo;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Weather.Tests;

[Trait("Category", "Unit")]
public sealed class OpenMeteoProviderTests
{
    [Theory]
    [InlineData("Portland, OR & vicinity")]
    [InlineData("97201")]
    public async Task GeocodingPreservesSeparateMatchesAndEncodesOnlySearchData(string input)
    {
        // Arrange
        var clients = new FakeClients("""
            {"results":[
                {"id":1,"name":"Portland","admin1":"Oregon","country":"United States","latitude":45.52,"longitude":-122.68,"elevation":15.0},
                {"id":2,"name":"Portland","admin1":"Maine","country":"United States","latitude":43.66,"longitude":-70.26},
                {"id":3,"name":"Invalid coordinates","longitude":10}
            ]}
            """);
        var provider = Provider(clients);

        // Act
        var matches = await provider.SearchAsync(input, default);

        // Assert
        Assert.Equal("weather-geocoding", clients.Name);
        Assert.Equal("/v1/search", clients.Uri!.AbsolutePath);
        var query = QueryHelpers.ParseQuery(clients.Uri.Query);
        Assert.Equal(["name", "count"], query.Keys);
        Assert.Equal(input, query["name"]);
        Assert.Collection(matches,
            place => Assert.Equal(("Portland", "Oregon", "United States", -122.68, (double?)15.0),
                (place.City, place.Region, place.Country, place.Longitude, place.Elevation)),
            place => Assert.Equal(("Portland", "Maine", "United States", -70.26, (double?)null),
                (place.City, place.Region, place.Country, place.Longitude, place.Elevation)));
    }

    [Fact]
    public async Task ForecastSendsCoordinatesOnlyAndPreservesModelTimeNullsAndZero()
    {
        // Arrange
        var clients = new FakeClients("""
            {"current":{"time":1797955200,"temperature_2m":8.3,"apparent_temperature":null,
            "wind_speed_10m":10,"precipitation":0}}
            """);
        var provider = Provider(clients);

        // Act
        var weather = await provider.ReadWeatherAsync(45.52, -122.68, default);

        // Assert
        Assert.Equal("weather-forecast", clients.Name);
        Assert.Equal("/v1/forecast", clients.Uri!.AbsolutePath);
        var query = QueryHelpers.ParseQuery(clients.Uri.Query);
        Assert.Equal(["latitude", "longitude", "current", "hourly", "daily", "forecast_hours", "forecast_days", "timezone",
            "temperature_unit", "wind_speed_unit", "precipitation_unit", "timeformat"], query.Keys);
        Assert.Equal("45.52", query["latitude"]);
        Assert.Equal("-122.68", query["longitude"]);
        Assert.Equal("temperature_2m,apparent_temperature,wind_speed_10m,relative_humidity_2m,precipitation,weather_code,is_day",
            query["current"]);
        Assert.Equal("temperature_2m,precipitation_probability,wind_speed_10m,wind_gusts_10m,weather_code,is_day", query["hourly"]);
        Assert.Equal("temperature_2m_max,temperature_2m_min,precipitation_probability_max,wind_speed_10m_max,"
            + "wind_gusts_10m_max,sunrise,sunset,weather_code", query["daily"]);
        Assert.Equal("48", query["forecast_hours"]);
        Assert.Equal("7", query["forecast_days"]);
        Assert.Equal("auto", query["timezone"]);
        Assert.Equal("unixtime", query["timeformat"]);
        Assert.Equal(new CurrentWeather(DateTimeOffset.FromUnixTimeSeconds(1797955200), 8.3, null, 10, null, 0), weather.Current);
        Assert.Equal(Retrieved, weather.RetrievedAt);
        Assert.Null(weather.Forecast);
    }

    [Theory]
    [InlineData(0, 1, WeatherCondition.Clear, true)]
    [InlineData(1, 0, WeatherCondition.MostlyClear, false)]
    [InlineData(2, null, WeatherCondition.PartlyCloudy, null)]
    [InlineData(3, 2, WeatherCondition.Cloudy, null)]
    [InlineData(48, null, WeatherCondition.Fog, null)]
    [InlineData(55, null, WeatherCondition.Drizzle, null)]
    [InlineData(57, null, WeatherCondition.FreezingDrizzle, null)]
    [InlineData(63, null, WeatherCondition.Rain, null)]
    [InlineData(67, null, WeatherCondition.FreezingRain, null)]
    [InlineData(77, null, WeatherCondition.Snow, null)]
    [InlineData(82, null, WeatherCondition.Showers, null)]
    [InlineData(85, null, WeatherCondition.Snow, null)]
    [InlineData(97, null, WeatherCondition.Thunderstorm, null)]
    [InlineData(99, null, WeatherCondition.Thunderstorm, null)]
    [InlineData(-1, 0, WeatherCondition.Unknown, false)]
    public async Task ForecastKeepsAConditionOnlyCurrentReading(int code, int? daylight, WeatherCondition condition, bool? isDay)
    {
        // Arrange
        var provider = Provider(new FakeClients(JsonSerializer.Serialize(new
        {
            current = new { time = 1797955200, weather_code = code, is_day = daylight },
        })));

        // Act
        var weather = await provider.ReadWeatherAsync(45.52, -122.68, default);

        // Assert
        Assert.NotNull(weather.Current);
        Assert.Equal((condition, isDay, (double?)null), (weather.Current.Condition, weather.Current.IsDay, weather.Current.Temperature));
    }

    [Fact]
    public async Task ForecastKeepsChronologicalOrderAcrossTheFallBackHourAndMarksMissingValues()
    {
        // Arrange
        // 2026-11-01: New York clocks go back at 02:00 EDT, so 01:00 local happens twice. Daily boundaries stay
        // at midnight in the response's fixed EDT offset, so November 2 starts at 23:00 EST on November 1.
        var clients = new FakeClients("""
            {"timezone":"America/New_York","utc_offset_seconds":-14400,
             "hourly":{"time":[1793516400,1793509200,1793512800],
                "temperature_2m":[4.5,6.1,5],"precipitation_probability":[20,10,null],
                "wind_speed_10m":[12,14,13],"wind_gusts_10m":[30,null,28],
                "weather_code":[null,0,100],"is_day":[1,0,null]},
             "daily":{"time":[1793592000,1793505600],
                "temperature_2m_max":[12,11],"temperature_2m_min":[2,null],"precipitation_probability_max":[35,40],
                "wind_speed_10m_max":[20,22],"wind_gusts_10m_max":[45,50],
                "sunrise":[1793620800,null],"sunset":[1793657400,1793571000],"weather_code":[73,null]}}
            """);
        var provider = Provider(clients);

        // Act
        var forecast = (await provider.ReadWeatherAsync(40.71, -74.01, default)).Forecast!;

        // Assert
        Assert.Equal("America/New_York", forecast.TimeZone.Id);
        Assert.Equal([1793509200, 1793512800, 1793516400], forecast.Hours.Select(hour => hour.Time.ToUnixTimeSeconds()));
        Assert.Equal([TimeSpan.FromHours(-4), TimeSpan.FromHours(-5), TimeSpan.FromHours(-5)],
            forecast.Hours.Select(hour => TimeZoneInfo.ConvertTime(hour.Time, forecast.TimeZone).Offset));
        Assert.Equal(new HourlyForecast(DateTimeOffset.FromUnixTimeSeconds(1793509200), 6.1, 10, 14, null)
        {
            Condition = WeatherCondition.Clear,
            IsDay = false,
        }, forecast.Hours[0]);
        Assert.Null(forecast.Hours[1].PrecipitationChance);
        Assert.Equal(WeatherCondition.Unknown, forecast.Hours[1].Condition);
        Assert.Null(forecast.Hours[1].IsDay);
        Assert.Null(forecast.Hours[2].Condition);
        Assert.True(forecast.Hours[2].IsDay);
        Assert.Equal([new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 2)], forecast.Days.Select(day => day.Date));
        Assert.Null(forecast.Days[0].Low);
        Assert.Null(forecast.Days[0].Sunrise);
        Assert.Null(forecast.Days[0].Condition);
        Assert.Equal(WeatherCondition.Snow, forecast.Days[1].Condition);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1793620800), forecast.Days[1].Sunrise);
    }

    [Fact]
    public void EarlierCurrentReadingsWithoutConditionFieldsStillDeserialize()
    {
        // Arrange
        const string json = """
            {"modelTime":"2026-12-22T16:00:00Z","temperature":8,"feelsLike":7,"windSpeed":10,"humidity":90,"precipitation":0}
            """;

        // Act
        var current = JsonSerializer.Deserialize<CurrentWeather>(json, JsonSerializerOptions.Web);

        // Assert
        Assert.Equal(new CurrentWeather(Retrieved, 8, 7, 10, 90, 0), current);
    }

    [Fact]
    public void EarlierHourlyForecastsWithoutConditionFieldsStillDeserialize()
    {
        // Arrange
        const string json = """
            {"time":"2026-12-22T17:00:00Z","temperature":9,"precipitationChance":20,"windSpeed":10,"windGusts":15}
            """;

        // Act
        var hour = JsonSerializer.Deserialize<HourlyForecast>(json, JsonSerializerOptions.Web);

        // Assert
        Assert.Equal(new HourlyForecast(Retrieved.AddHours(1), 9, 20, 10, 15), hour);
    }

    [Fact]
    public void EarlierDailyForecastsWithoutConditionFieldsStillDeserialize()
    {
        // Arrange
        const string json = """
            {"date":"2026-12-22","high":9,"low":2,"precipitationChance":40,"windSpeed":12,"windGusts":30,"sunrise":null,"sunset":null}
            """;

        // Act
        var day = JsonSerializer.Deserialize<DailyForecast>(json, JsonSerializerOptions.Web);

        // Assert
        Assert.Equal(new DailyForecast(new(2026, 12, 22), 9, 2, 40, 12, 30, null, null), day);
    }

    [Fact]
    public async Task ForecastFallsBackToTheReportedOffsetForAnUnknownTimeZone()
    {
        // Arrange
        var provider = Provider(new FakeClients("""
            {"timezone":"Not/AZone","utc_offset_seconds":19800,"hourly":{"time":[1797955200],"temperature_2m":[25]}}
            """));

        // Act
        var forecast = (await provider.ReadWeatherAsync(19.07, 72.88, default)).Forecast!;

        // Assert
        Assert.Equal(TimeSpan.FromHours(5.5), forecast.TimeZone.BaseUtcOffset);
        Assert.Equal("UTC+05:30", forecast.TimeZone.Id);
        Assert.Empty(forecast.Days);
    }

    [Fact]
    public async Task ForecastRejectsMismatchedSeries()
    {
        // Arrange
        var provider = Provider(new FakeClients("""{"timezone":"UTC","hourly":{"time":[1797955200,1797958800],"temperature_2m":[25]}}"""));

        // Act & Assert
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.ReadWeatherAsync(19.07, 72.88, default));
    }

    [Fact]
    public async Task AnEmptySearchResponseHasNoMatches()
    {
        // Arrange
        var provider = Provider(new FakeClients("{}"));

        // Act
        var matches = await provider.SearchAsync("Paris", default);

        // Assert
        Assert.Empty(matches);
    }

    [Fact]
    public async Task AnEmptyForecastResponseHasNoReadingOrForecast()
    {
        // Arrange
        var provider = Provider(new FakeClients("{}"));

        // Act
        var empty = await provider.ReadWeatherAsync(48.85, 2.35, default);

        // Assert
        Assert.Null(empty.Current);
        Assert.Null(empty.Forecast);
    }

    [Fact]
    public async Task ASearchProviderErrorIsUnavailable()
    {
        // Arrange
        var provider = Provider(new FakeClients("{}") { Status = HttpStatusCode.TooManyRequests });

        // Act & Assert
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.SearchAsync("Paris", default));
    }

    [Fact]
    public async Task ACurrentReadingWithoutATimeIsUnavailable()
    {
        // Arrange
        var provider = Provider(new FakeClients("""{"current":{"temperature_2m":4}}"""));

        // Act & Assert
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.ReadWeatherAsync(48.85, 2.35, default));
    }

    [Fact]
    public async Task BothEndpointsShareTheBudgetWithinTheRollingWindow()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var clients = new FakeClients("{}");
        var provider = Provider(clients, clock);
        for (var index = 0; index < 249; index++)
            await provider.SearchAsync("Paris", default);
        await provider.ReadWeatherAsync(48.85, 2.35, default);
        clock.Advance(TimeSpan.FromMinutes(59));

        // Act
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.SearchAsync("Paris", default));

        // Assert
        Assert.Equal(250, clients.Requests);
    }

    [Fact]
    public async Task TheBudgetRecoversAfterTheRollingWindow()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var clients = new FakeClients("{}");
        var provider = Provider(clients, clock);
        for (var index = 0; index < 249; index++)
            await provider.SearchAsync("Paris", default);
        await provider.ReadWeatherAsync(48.85, 2.35, default);
        clock.Advance(TimeSpan.FromMinutes(60));

        // Act
        await provider.SearchAsync("Paris", default);

        // Assert
        Assert.Equal(251, clients.Requests);
    }

    private static readonly DateTimeOffset Retrieved = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);

    private static TestWeather Provider(FakeClients clients, FakeTimeProvider? clock = null) =>
        WeatherTestServices.Resolve(tayOs => tayOs.AddOpenMeteo(), clients, clock ?? new(Retrieved));

    private sealed class FakeClients(string content) : IHttpClientFactory
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Content { get; set; } = content;
        public int Requests { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Name { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Name = name;
            return new(CreateFakeHandler(this)) { BaseAddress = new("https://weather.example.test/") };
        }

        private static ScriptedHttpHandler CreateFakeHandler(FakeClients clients) => new((request, cancellationToken) =>
        {
            clients.Requests++;
            clients.Uri = request.RequestUri;
            Assert.Empty(request.Headers);
            return Task.FromResult(new HttpResponseMessage(clients.Status)
            {
                Content = new StringContent(clients.Content, Encoding.UTF8, "application/json"),
            });
        });
    }
}
