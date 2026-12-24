using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
        var places = new FakePlaces([new(Seattle with { Id = 2, City = "Tacoma" }, null, false), new(Seattle, "Home", true)],
            TemperatureUnit.Fahrenheit);
        var forecast = new FakeForecast(new(Retrieved, null, new(TimeZoneInfo.Utc, [],
            [new(Day.AddDays(-1), 1, 0, 0, null, null, null, null), new(Day, 10, 5, 40, null, null, null, null)])));

        var weather = await (await DailyAsync(places, forecast)).ReadAsync(Day, default);

        Assert.Equal(new DailyWeather("Home", Day, 50, 41, 40, true, Retrieved, Credit), weather);
        Assert.Equal((Seattle.Latitude, Seattle.Longitude), forecast.Requested);
    }

    [Fact]
    public async Task NoDefaultPlaceReadsNothingAndAMissingOrFailingForecastIsUnavailable()
    {
        var undecided = new FakePlaces([new(Seattle, null, false)]);
        var saved = new FakePlaces([new(Seattle, null, true)]);
        var failing = new FakeForecast(null);

        Assert.Null(await (await DailyAsync(undecided, failing)).ReadAsync(Day, default));
        Assert.Null(failing.Requested);
        await Assert.ThrowsAsync<DailyWeatherUnavailableException>(async () => await (await DailyAsync(saved, null)).ReadAsync(Day, default));
        var failure = await Assert.ThrowsAsync<DailyWeatherUnavailableException>(async () =>
            await (await DailyAsync(saved, failing)).ReadAsync(Day, default));
        Assert.IsType<WeatherUnavailableException>(failure.InnerException);
        var past = new FakeForecast(new(Retrieved, null, new(TimeZoneInfo.Utc, [], [new(Day.AddDays(-1), 1, 0, 0, null, null, null, null)])));
        await Assert.ThrowsAsync<DailyWeatherUnavailableException>(async () => await (await DailyAsync(saved, past)).ReadAsync(Day, default));
    }

    private static async Task<IDailyWeather> DailyAsync(IWeatherPlaces places, FakeForecast? forecast)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        WeatherTestUser.Register(builder.Services, places, new());
        builder.TayOs.AddWeather();
        if (forecast is not null)
        {
            builder.Services.AddSingleton(forecast);
            builder.TayOs.AddFeatureProvider<IWeatherPlaceFeatureContext, FakeForecastLink>();
        }
        var scope = await WeatherTestUser.OpenAsync(builder.Services.BuildServiceProvider());
        return scope.GetRequiredService<IDailyWeather>();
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
        public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, CancellationToken ct)
        {
            context.Host.Features.Set<IForecastFeature>(new Feature(forecast, context.Host));
            return ValueTask.CompletedTask;
        }

        private sealed class Feature(FakeForecast forecast, IWeatherPlace place) : IForecastFeature
        {
            public WeatherCredit Credit => DailyWeatherTests.Credit;

            public Task<WeatherReport> ReadWeatherAsync(CancellationToken ct) => forecast.ReadAsync(place.Latitude, place.Longitude);
        }
    }
}
