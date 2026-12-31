using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Papers;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;
using Xunit;

namespace TayOs.Weather.Tests;

[Trait("Category", "Unit")]
public sealed class DailyWeatherTests
{
    private static readonly DateOnly Day = new(2026, 12, 21);
    private static readonly DateTimeOffset Retrieved = new(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
    private static readonly WeatherCredit Credit = new("Example Weather", "https://weather.example.com/", "CC BY 4.0",
        "https://creativecommons.org/licenses/by/4.0/");
    private static readonly WeatherLocation Seattle = new(1, "Seattle", "Washington", "United States", 47.6, -122.3);

    [Fact]
    public async Task TheDefaultPlacesForecastForTheDateIsInTheOwnersUnit()
    {
        // Arrange
        var places = new FakePlaces([new(Seattle with { Id = 2, City = "Tacoma" }, null, false), new(Seattle, "Home", true)],
            TemperatureUnit.Fahrenheit);
        var forecast = new FakeForecast(new(Retrieved, null, new(TimeZoneInfo.Utc, [],
            [new(Day.AddDays(-1), 1, 0, 0, null, null, null, null), new(Day, 10, 5, 40, null, null, null, null)])));
        var daily = await DailyAsync(places, forecast);

        // Act
        var weather = await daily.ReadAsync(Day, default);

        // Assert
        Assert.Equal(new DailyWeather("Home", Day, 50, 41, 40, true, Retrieved), weather);
        Assert.Equal((Seattle.Latitude, Seattle.Longitude), forecast.Requested);
    }

    [Fact]
    public async Task NoDefaultPlaceReadsNothingWithoutRequestingAForecast()
    {
        // Arrange
        var undecided = new FakePlaces([new(Seattle, null, false)]);
        var failing = new FakeForecast(null);
        var daily = await DailyAsync(undecided, failing);

        // Act
        var weather = await daily.ReadAsync(Day, default);

        // Assert
        Assert.Null(weather);
        Assert.Null(failing.Requested);
    }

    [Fact]
    public async Task ADefaultPlaceWithoutAForecastIsUnavailable()
    {
        // Arrange
        var daily = await DailyAsync(new FakePlaces([new(Seattle, null, true)]), null);

        // Act & Assert
        await Assert.ThrowsAsync<DailyWeatherUnavailableException>(async () => await daily.ReadAsync(Day, default));
    }

    [Fact]
    public async Task AFailingForecastIsUnavailableWithTheForecastFailureAsItsCause()
    {
        // Arrange
        var daily = await DailyAsync(new FakePlaces([new(Seattle, null, true)]), new FakeForecast(null));

        // Act
        var failure = await Assert.ThrowsAsync<DailyWeatherUnavailableException>(async () => await daily.ReadAsync(Day, default));

        // Assert
        Assert.IsType<WeatherUnavailableException>(failure.InnerException);
    }

    [Fact]
    public async Task AForecastWithoutTheDateIsUnavailable()
    {
        // Arrange
        var past = new FakeForecast(new(Retrieved, null, new(TimeZoneInfo.Utc, [], [new(Day.AddDays(-1), 1, 0, 0, null, null, null, null)])));
        var daily = await DailyAsync(new FakePlaces([new(Seattle, null, true)]), past);

        // Act & Assert
        await Assert.ThrowsAsync<DailyWeatherUnavailableException>(async () => await daily.ReadAsync(Day, default));
    }

    private static async Task<IDailyWeather> DailyAsync(IWeatherPlaces places, FakeForecast? forecast)
        => (await WeatherTestUser.OpenAsync(WeatherServices(places, forecast))).DailyWeather!;

    [Theory]
    [InlineData(false, false, null, null)]
    [InlineData(true, false, null, "The weather forecast could not be loaded.")]
    [InlineData(true, true, "Home · High 54°F · Low 41°F · 40% chance of precipitation", null)]
    public async Task RegisteredMastheadUsesTheDeviceDateAndSuppliesTheDisplayText(
        bool isDefault, bool available, string? text, string? notice)
    {
        // Arrange
        var places = new FakePlaces([new(Seattle, "Home", isDefault)], TemperatureUnit.Fahrenheit);
        var forecast = new FakeForecast(available
            ? new(Retrieved, null, new(TimeZoneInfo.Utc, [], [new(Day, 12.4, 5, 40, null, null, null, null)]))
            : null);
        await using var services = WeatherServices(places, forecast);
        await using var user = await WeatherTestUser.OpenAsync(services);
        var context = new PaperReadContext(new(2026, 12, 22, 1, 30, 0, TimeSpan.Zero),
            TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles")) { User = user };

        // Act
        var content = await user.Services.GetRequiredService<ITodayPaperMastheadContributor>().ReadAsync(context, default);

        // Assert
        Assert.Equal(text, content?.Text);
        Assert.Equal(notice, content?.Notice);
        if (!isDefault)
        {
            Assert.Null(content);
            Assert.Null(forecast.Requested);
        }
    }

    private static ServiceProvider WeatherServices(IWeatherPlaces places, FakeForecast? forecast)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging().AddSingleton<ITransientFailureDetector, NoTransientFailures>();
        WeatherTestUser.Register(builder.TayOs, places, new());
        builder.TayOs.AddWeather();
        if (forecast is not null)
        {
            builder.Services.AddSingleton(forecast);
            builder.TayOs.AddFeatureProvider<IWeatherPlaceFeatureContext, FakeForecastLink>();
        }
        return builder.Services.BuildServiceProvider();
    }

    private sealed class NoTransientFailures : ITransientFailureDetector
    {
        public bool IsTransient(Exception? exception) => false;
    }

    /// <summary>Returns <paramref name="report"/>, or reports the forecast unavailable when it is null.</summary>
    private sealed class FakeForecast(WeatherReport? report)
    {
        public (double, double)? Requested { get; private set; }

        public Task<WeatherReport> ReadAsync(double latitude, double longitude)
        {
            Requested = (latitude, longitude);
            return report is null ? throw new WeatherUnavailableException() : Task.FromResult(report);
        }
    }

    private sealed class FakeForecastLink(FakeForecast forecast) : IFeatureProvider<IWeatherPlaceFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set<IForecastFeature>(new Feature(forecast, context.Host));
            return next();
        }

        private sealed class Feature(FakeForecast forecast, IWeatherPlace place) : IForecastFeature
        {
            public WeatherCredit Credit => DailyWeatherTests.Credit;

            public Task<WeatherReport> ReadWeatherAsync(CancellationToken ct) => forecast.ReadAsync(place.Latitude, place.Longitude);
        }
    }
}
