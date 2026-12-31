using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Provider.Noaa;
using TayOs.Provider.OpenMeteo;
using TayOs.Services;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Weather.Tests;

[Trait("Category", "Unit")]
public sealed class SnowForecastTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 6, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(50.116, -122.957, false, false)] // Whistler
    [InlineData(48.859, -121.666, true, true)]   // Mt Baker
    [InlineData(49.103, -117.820, false, true)] // Red Mountain
    [InlineData(48.367, -116.622, true, false)] // Schweitzer
    [InlineData(49.001, -121.645, false, false)]
    [InlineData(48.999, -121.645, false, true)] // Conservative buffer on US side
    public async Task BothRegistrationOrdersSelectOffline(double lat, double lon, bool noaa, bool reverse)
    {
        // Arrange
        var clients = new Fixtures();
        await using var services = WeatherTestServices.Build(builder => reverse
            ? builder.AddNoaa().AddOpenMeteo() : builder.AddOpenMeteo().AddNoaa(), clients, new FakeTimeProvider(Now));

        // Act
        var feature = await BindAsync(services, lat, lon);

        // Assert
        Assert.Equal(noaa ? "National Weather Service" : "Open-Meteo.com (CC BY 4.0)", feature.Credit.Name);
        Assert.Empty(clients.Requests);
    }

    [Fact]
    public async Task NwsSplitsSixHourAmountsAtLocalMidnight()
    {
        // Arrange
        await using var services = WeatherTestServices.Build(builder => builder.AddNoaa(), new Fixtures(), new FakeTimeProvider(Now));
        var feature = await BindAsync(services, 48.859, -121.666);

        // Act
        var forecast = Assert.IsType<SnowForecast>(await feature.ReadAsync(default));

        // Assert
        Assert.Equal(24, forecast.Next24Hours);
        Assert.Equal(24, forecast.Next72Hours);
        Assert.Equal(2, forecast.Days[0].Centimetres);
        Assert.Equal(new DateOnly(2026, 12, 28), forecast.Days[0].Date);
        Assert.Equal(22, forecast.Days[1].Centimetres);
        Assert.Equal(1400, forecast.SnowLevel);
        Assert.Equal(Now.AddHours(-2), forecast.AsOf);
    }

    [Fact]
    public async Task NwsReusesTheGridForANearbyResortOfAnotherOwner()
    {
        // Arrange
        var clients = new Fixtures();
        await using var services = WeatherTestServices.Build(builder => builder.AddNoaa(), clients, new FakeTimeProvider(Now));
        var first = await BindAsync(services, 48.859, -121.666);
        var neighbour = await BindAsync(services, 48.861, -121.663);
        await first.ReadAsync(default);

        // Act
        await neighbour.ReadAsync(default);

        // Assert
        Assert.Equal(2, clients.Requests.Count(uri => uri.AbsolutePath.StartsWith("/points/", StringComparison.Ordinal)));
        Assert.Single(clients.Requests, uri => uri.AbsolutePath == "/gridpoints/SEW/1,2");
    }

    [Fact]
    public async Task NwsRereadsWithinFifteenMinutesComeFromTheCache()
    {
        // Arrange
        var clients = new Fixtures();
        await using var services = WeatherTestServices.Build(builder => builder.AddNoaa(), clients, new FakeTimeProvider(Now));
        var feature = await BindAsync(services, 48.859, -121.666);
        await feature.ReadAsync(default);
        var count = clients.Requests.Count;

        // Act
        await feature.ReadAsync(default);

        // Assert
        Assert.Equal(count, clients.Requests.Count);
    }

    [Fact]
    public async Task NwsRefreshesTheGridAfterFifteenMinutesButKeepsThePointLookup()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var clients = new Fixtures();
        await using var services = WeatherTestServices.Build(builder => builder.AddNoaa(), clients, clock);
        var feature = await BindAsync(services, 48.859, -121.666);
        await feature.ReadAsync(default);
        clock.Advance(TimeSpan.FromMinutes(15));

        // Act
        await feature.ReadAsync(default);

        // Assert
        Assert.Equal(2, clients.Requests.Count(uri => uri.AbsolutePath == "/gridpoints/SEW/1,2"));
        Assert.Single(clients.Requests, uri => uri.AbsolutePath.StartsWith("/points/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenMeteoUsesElevationAndHourlySnowfallAndDoesNotTurnMissingIntoZero()
    {
        // Arrange
        var clients = new Fixtures();
        await using var services = WeatherTestServices.Build(builder => builder.AddOpenMeteo(), clients, new FakeTimeProvider(Now));
        var feature = await BindAsync(services, 50.116, -122.957, 2284);

        // Act
        var forecast = Assert.IsType<SnowForecast>(await feature.ReadAsync(default));

        // Assert
        Assert.Equal(12, forecast.Next24Hours);
        Assert.Null(forecast.Next72Hours);
        Assert.Equal(1, forecast.Days[0].Centimetres);
        Assert.Equal(11, forecast.Days[1].Centimetres);
        Assert.Null(forecast.Days[2].Centimetres);
        Assert.Equal(0, forecast.Days[4].Centimetres);
        Assert.Null(forecast.SnowLevel);
        var uri = Assert.Single(clients.Requests);
        Assert.Equal("/v1/forecast", uri.AbsolutePath);
        var query = QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal("2284", query["elevation"]);
        Assert.Equal("snowfall", query["hourly"]);
        Assert.Equal("50.116", query["latitude"]);
    }

    [Fact]
    public async Task OpenMeteoReusesTheForecastForAnotherOwnerOfTheSameResort()
    {
        // Arrange
        var clients = new Fixtures();
        await using var services = WeatherTestServices.Build(builder => builder.AddOpenMeteo(), clients, new FakeTimeProvider(Now));
        var feature = await BindAsync(services, 50.116, -122.957, 2284);
        var anotherOwner = await BindAsync(services, 50.116, -122.957, 2284);
        await feature.ReadAsync(default);

        // Act
        await anotherOwner.ReadAsync(default);

        // Assert
        Assert.Single(clients.Requests);
    }

    [Theory]
    [InlineData(48.859, -121.666)]
    [InlineData(50.116, -122.957)]
    public async Task ABoundFeatureChecksItsOwnerBeforeEvenReadingAWarmCache(double lat, double lon)
    {
        // Arrange
        var clients = new Fixtures();
        await using var services = WeatherTestServices.Build(builder => builder.AddNoaa().AddOpenMeteo(), clients, new FakeTimeProvider(Now));
        var allowed = await BindAsync(services, lat, lon);
        var denied = await BindAsync(services, lat, lon, enabled: false);
        await allowed.ReadAsync(default);
        var count = clients.Requests.Count;

        // Act
        await Assert.ThrowsAsync<ProviderDisabledException>(() => denied.ReadAsync(default));

        // Assert
        Assert.Equal(count, clients.Requests.Count);
    }

    private static async Task<ISnowForecastFeature> BindAsync(IServiceProvider services, double lat, double lon,
        double? elevation = null, bool enabled = true)
    {
        using var scope = services.CreateScope();
        var resort = new Resort(lat, lon, elevation);
        await scope.ServiceProvider.GetRequiredService<IFeatureChain<ISkiResortFeatureContext>>()
            .AddFeaturesAsync(new Context(resort, scope.ServiceProvider, new Owner(enabled)), default);
        return resort.Features.GetRequiredFeature<ISnowForecastFeature>();
    }

    private sealed record Resort(double Latitude, double Longitude, double? Elevation) : ISkiResort
    {
        public long Id => 1;
        public string Name => "Resort";
        public Uri? Link => null;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed record Context(ISkiResort Host, IServiceProvider Services, ITayOsUser User) : ISkiResortFeatureContext;

    private sealed class Owner(bool enabled) : ITayOsUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection { [typeof(IUserProviders)] = new Policy(enabled) };
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class Policy(bool enabled) : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(enabled);
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool value, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Fixtures : IHttpClientFactory
    {
        public List<Uri> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(CreateHandler(Requests)) { BaseAddress = new("https://weather.example.test/") };

        private static ScriptedHttpHandler CreateHandler(List<Uri> requests) => new((request, cancellationToken) =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri);
            var body = uri.AbsolutePath switch
            {
                "/gridpoints/SEW/1,2" => GridJson(),
                "/v1/forecast" => OpenMeteoJson(),
                var path when path.StartsWith("/points/", StringComparison.Ordinal) => """
                    {"properties":{"gridId":"SEW","gridX":1,"gridY":2,"timeZone":"America/Los_Angeles",
                    "forecastGridData":"https://unexpected.example/gridpoints/SEW/1,2"}}
                    """,
                _ => throw new InvalidOperationException($"Unexpected fixture path {uri.AbsolutePath}"),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        });
    }

    private static string GridJson() => JsonSerializer.Serialize(new
    {
        properties = new
        {
            updateTime = Now.AddHours(-2),
            validTimes = $"{Now:O}/P6D",
            snowfallAmount = new
            {
                uom = "wmoUnit:mm",
                values = Enumerable.Range(0, 24).Select(i => new { validTime = $"{Now.AddHours(6 * i):O}/PT6H", value = i < 4 ? 60 : 0 }),
            },
            snowLevel = new { uom = "wmoUnit:m", values = new[] { new { validTime = $"{Now:O}/PT6H", value = 1400 } } },
        },
    });

    private static string OpenMeteoJson() => JsonSerializer.Serialize(new
    {
        timezone = "Etc/GMT+8",
        hourly_units = new { snowfall = "cm" },
        hourly = new
        {
            time = Enumerable.Range(1, 120).Select(i => Now.AddHours(i).ToUnixTimeSeconds()),
            snowfall = Enumerable.Range(1, 120).Select(i => i == 30 ? (double?)null : i <= 24 ? 0.5 : 0),
        },
    });
}
