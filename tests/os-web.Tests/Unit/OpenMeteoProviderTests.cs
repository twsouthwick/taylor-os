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

        var weather = await Provider(clients).ReadCurrentAsync(45.52, -122.68, default);

        Assert.Equal(OpenMeteoProvider.ForecastClient, clients.Name);
        Assert.Equal("/v1/forecast", clients.Uri!.AbsolutePath);
        var query = QueryHelpers.ParseQuery(clients.Uri.Query);
        Assert.Equal(["latitude", "longitude", "current", "temperature_unit", "wind_speed_unit", "precipitation_unit", "timeformat"], query.Keys);
        Assert.Equal("45.52", query["latitude"]);
        Assert.Equal("-122.68", query["longitude"]);
        Assert.Equal("unixtime", query["timeformat"]);
        Assert.Equal(new CurrentWeather(DateTimeOffset.FromUnixTimeSeconds(1797955200), 8.3, null, 10, null, 0), weather);
    }

    [Fact]
    public async Task DistinguishesEmptyResponsesFromProviderErrors()
    {
        var clients = new FakeClients("{}");
        var provider = Provider(clients);
        Assert.Empty(await provider.SearchAsync("Paris", default));
        Assert.Null(await provider.ReadCurrentAsync(48.85, 2.35, default));

        clients.Status = HttpStatusCode.TooManyRequests;
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.SearchAsync("Paris", default));
        clients.Status = HttpStatusCode.OK;
        clients.Content = """{"current":{"temperature_2m":4}}""";
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.ReadCurrentAsync(48.85, 2.35, default));
    }

    [Fact]
    public async Task BothEndpointsShareTheBudgetAndRecoverAfterTheRollingWindow()
    {
        var clock = new FakeTimeProvider();
        var clients = new FakeClients("{}");
        var provider = Provider(clients, clock);
        for (var index = 0; index < 249; index++)
            await provider.SearchAsync("Paris", default);
        await provider.ReadCurrentAsync(48.85, 2.35, default);

        clock.Advance(TimeSpan.FromMinutes(59));
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => provider.SearchAsync("Paris", default));
        Assert.Equal(250, clients.Requests);
        clock.Advance(TimeSpan.FromMinutes(1));
        await provider.SearchAsync("Paris", default);
        Assert.Equal(251, clients.Requests);
    }

    private static OpenMeteoProvider Provider(FakeClients clients, FakeTimeProvider? clock = null) =>
        new(clients, new(clock ?? new()), NullLogger<OpenMeteoProvider>.Instance);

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
