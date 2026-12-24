using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Plugins;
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
        var provider = new FakeProvider(new(Retrieved, null, new(TimeZoneInfo.Utc, [],
            [new(Day.AddDays(-1), 1, 0, 0, null, null, null, null), new(Day, 10, 5, 40, null, null, null, null)])));

        var weather = await Daily(places, provider).ReadAsync(Day, default);

        Assert.Equal(new DailyWeather("Home", Day, 50, 41, 40, true, Retrieved, Credit), weather);
        Assert.Equal((Seattle.Latitude, Seattle.Longitude), provider.Requested);
    }

    [Fact]
    public async Task NoDefaultPlaceReadsNothingAndAMissingOrFailingProviderIsUnavailable()
    {
        var undecided = new FakePlaces([new(Seattle, null, false)], TemperatureUnit.Celsius);
        var saved = new FakePlaces([new(Seattle, null, true)], TemperatureUnit.Celsius);
        var provider = new FakeProvider(null);

        Assert.Null(await Daily(undecided, provider).ReadAsync(Day, default));
        Assert.Null(provider.Requested);
        await Assert.ThrowsAsync<DailyWeatherUnavailableException>(() => Daily(saved, null).ReadAsync(Day, default));
        var failure = await Assert.ThrowsAsync<DailyWeatherUnavailableException>(() => Daily(saved, provider).ReadAsync(Day, default));
        Assert.IsType<WeatherUnavailableException>(failure.InnerException);
        var past = new FakeProvider(new(Retrieved, null, new(TimeZoneInfo.Utc, [], [new(Day.AddDays(-1), 1, 0, 0, null, null, null, null)])));
        await Assert.ThrowsAsync<DailyWeatherUnavailableException>(() => Daily(saved, past).ReadAsync(Day, default));
    }

    private static IDailyWeather Daily(IWeatherPlaces places, IWeatherProvider? provider)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton(places);
        if (provider is not null)
            builder.Services.AddSingleton(provider);
        builder.TayOs.AddWeather();
        return builder.Services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<IDailyWeather>();
    }

    private sealed class FakePlaces(IReadOnlyList<SavedWeatherPlace> places, TemperatureUnit unit) : IWeatherPlaces
    {
        public Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct) => Task.FromResult(places);
        public Task<TemperatureUnit> ReadUnitAsync(CancellationToken ct) => Task.FromResult(unit);
        public Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RenameAsync(long id, string label, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> SetDefaultAsync(long id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> SetUnitAsync(TemperatureUnit unit, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Returns <paramref name="report"/>, or reports the provider unavailable when it is null.</summary>
    private sealed class FakeProvider(WeatherReport? report) : IWeatherProvider
    {
        public WeatherCredit Credit => DailyWeatherTests.Credit;

        public (double, double)? Requested { get; private set; }

        public Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct) => throw new NotSupportedException();

        public Task<WeatherReport> ReadWeatherAsync(double latitude, double longitude, CancellationToken ct)
        {
            Requested = (latitude, longitude);
            return report is null ? throw new WeatherUnavailableException() : Task.FromResult(report);
        }
    }
}
