using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes.Weather;
using TayOs.Services.Weather;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class OpenMeteoProviderTests
{
    [Theory]
    [InlineData("Portland, OR & vicinity")]
    [InlineData("97201")]
    public async Task GeocodingPreservesSeparateMatchesAndEncodesOnlySearchData(string input)
    {
        var clients = new FakeClients("""
            {"results":[
                {"id":1,"name":"Portland","admin1":"Oregon","country":"United States","latitude":45.52,"longitude":-122.68},
                {"id":2,"name":"Portland","admin1":"Maine","country":"United States","latitude":43.66,"longitude":-70.26},
                {"id":3,"name":"Invalid coordinates","longitude":10}
            ]}
            """);

        var matches = await Provider(clients).SearchAsync(input, default);

        Assert.Equal(OpenMeteoProvider.GeocodingClient, clients.Name);
        Assert.Equal("/v1/search", clients.Uri!.AbsolutePath);
        var query = QueryHelpers.ParseQuery(clients.Uri.Query);
        Assert.Equal(["name", "count"], query.Keys);
        Assert.Equal(input, query["name"]);
        Assert.Collection(matches,
            place => Assert.Equal(("Portland", "Oregon", "United States", -122.68), (place.City, place.Region, place.Country, place.Longitude)),
            place => Assert.Equal(("Portland", "Maine", "United States", -70.26), (place.City, place.Region, place.Country, place.Longitude)));
    }

    [Fact]
    public async Task ForecastSendsCoordinatesOnlyAndPreservesModelTimeNullsAndZero()
    {
        var clients = new FakeClients("""
            {"current":{"time":1797955200,"temperature_2m":8.3,"apparent_temperature":null,
            "wind_speed_10m":10,"precipitation":0}}
            """);

        var weather = await Provider(clients).ReadWeatherAsync(45.52, -122.68, default);

        Assert.Equal(OpenMeteoProvider.ForecastClient, clients.Name);
        Assert.Equal("/v1/forecast", clients.Uri!.AbsolutePath);
        var query = QueryHelpers.ParseQuery(clients.Uri.Query);
        Assert.Equal(["latitude", "longitude", "current", "hourly", "daily", "forecast_hours", "forecast_days", "timezone",
            "temperature_unit", "wind_speed_unit", "precipitation_unit", "timeformat"], query.Keys);
        Assert.Equal("45.52", query["latitude"]);
        Assert.Equal("-122.68", query["longitude"]);
        Assert.Equal("48", query["forecast_hours"]);
        Assert.Equal("7", query["forecast_days"]);
        Assert.Equal("auto", query["timezone"]);
        Assert.Equal("unixtime", query["timeformat"]);
        Assert.Equal(new CurrentWeather(DateTimeOffset.FromUnixTimeSeconds(1797955200), 8.3, null, 10, null, 0), weather.Current);
        Assert.Equal(Retrieved, weather.RetrievedAt);
        Assert.Null(weather.Forecast);
    }

    [Fact]
    public async Task ForecastKeepsChronologicalOrderAcrossTheFallBackHourAndMarksMissingValues()
    {
        // 2026-11-01: New York clocks go back at 02:00 EDT, so 01:00 local happens twice. Daily boundaries stay
        // at midnight in the response's fixed EDT offset, so November 2 starts at 23:00 EST on November 1.
        var clients = new FakeClients("""
            {"timezone":"America/New_York","utc_offset_seconds":-14400,
             "hourly":{"time":[1793516400,1793509200,1793512800],
                "temperature_2m":[4.5,6.1,5],"precipitation_probability":[20,10,null],
                "wind_speed_10m":[12,14,13],"wind_gusts_10m":[30,null,28]},
             "daily":{"time":[1793592000,1793505600],
                "temperature_2m_max":[12,11],"temperature_2m_min":[2,null],"precipitation_probability_max":[35,40],
                "wind_speed_10m_max":[20,22],"wind_gusts_10m_max":[45,50],
                "sunrise":[1793620800,null],"sunset":[1793657400,1793571000]}}
            """);

        var forecast = (await Provider(clients).ReadWeatherAsync(40.71, -74.01, default)).Forecast!;

        Assert.Equal("America/New_York", forecast.TimeZone.Id);
        Assert.Equal([1793509200, 1793512800, 1793516400], forecast.Hours.Select(hour => hour.Time.ToUnixTimeSeconds()));
        Assert.Equal([TimeSpan.FromHours(-4), TimeSpan.FromHours(-5), TimeSpan.FromHours(-5)],
            forecast.Hours.Select(hour => TimeZoneInfo.ConvertTime(hour.Time, forecast.TimeZone).Offset));
        Assert.Equal(new HourlyForecast(DateTimeOffset.FromUnixTimeSeconds(1793509200), 6.1, 10, 14, null), forecast.Hours[0]);
        Assert.Null(forecast.Hours[1].PrecipitationChance);
        Assert.Equal([new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 2)], forecast.Days.Select(day => day.Date));
        Assert.Null(forecast.Days[0].Low);
        Assert.Null(forecast.Days[0].Sunrise);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1793620800), forecast.Days[1].Sunrise);
    }

    [Fact]
    public async Task ForecastFallsBackToTheReportedOffsetAndRejectsMismatchedSeries()
    {
        var clients = new FakeClients("""
            {"timezone":"Not/AZone","utc_offset_seconds":19800,"hourly":{"time":[1797955200],"temperature_2m":[25]}}
            """);
        var provider = Provider(clients);

        var forecast = (await provider.ReadWeatherAsync(19.07, 72.88, default)).Forecast!;
        Assert.Equal(TimeSpan.FromHours(5.5), forecast.TimeZone.BaseUtcOffset);
        Assert.Equal("UTC+05:30", forecast.TimeZone.Id);
        Assert.Empty(forecast.Days);

        clients.Content = """{"timezone":"UTC","hourly":{"time":[1797955200,1797958800],"temperature_2m":[25]}}""";
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.ReadWeatherAsync(19.07, 72.88, default));
    }

    [Fact]
    public async Task DistinguishesEmptyResponsesFromProviderErrors()
    {
        var clients = new FakeClients("{}");
        var provider = Provider(clients);
        Assert.Empty(await provider.SearchAsync("Paris", default));
        var empty = await provider.ReadWeatherAsync(48.85, 2.35, default);
        Assert.Null(empty.Current);
        Assert.Null(empty.Forecast);

        clients.Status = HttpStatusCode.TooManyRequests;
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.SearchAsync("Paris", default));
        clients.Status = HttpStatusCode.OK;
        clients.Content = """{"current":{"temperature_2m":4}}""";
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.ReadWeatherAsync(48.85, 2.35, default));
    }

    [Fact]
    public async Task BothEndpointsShareTheBudgetAndRecoverAfterTheRollingWindow()
    {
        var clock = new FakeTimeProvider();
        var clients = new FakeClients("{}");
        var provider = Provider(clients, clock);
        for (var index = 0; index < 249; index++)
            await provider.SearchAsync("Paris", default);
        await provider.ReadWeatherAsync(48.85, 2.35, default);

        clock.Advance(TimeSpan.FromMinutes(59));
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.SearchAsync("Paris", default));
        Assert.Equal(250, clients.Requests);
        clock.Advance(TimeSpan.FromMinutes(1));
        await provider.SearchAsync("Paris", default);
        Assert.Equal(251, clients.Requests);
    }

    private static readonly DateTimeOffset Retrieved = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);

    private static OpenMeteoProvider Provider(FakeClients clients, FakeTimeProvider? clock = null)
    {
        clock ??= new(Retrieved);
        return new(clients, new(clock), clock, NullLogger<OpenMeteoProvider>.Instance);
    }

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
            return new(new FakeHandler(this)) { BaseAddress = new("https://weather.example.test/") };
        }

        private sealed class FakeHandler(FakeClients clients) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                clients.Requests++;
                clients.Uri = request.RequestUri;
                Assert.Empty(request.Headers);
                return Task.FromResult(new HttpResponseMessage(clients.Status)
                {
                    Content = new StringContent(clients.Content, Encoding.UTF8, "application/json"),
                });
            }
        }
    }
}
