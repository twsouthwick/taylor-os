using NSubstitute;
using TayOs.Components.Panes.Weather;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using Module = TayOs.Weather;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class WeatherPaneInputsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 20, 0, 0, TimeSpan.Zero);
    private static readonly WeatherLocation Oregon = new(1, "Portland", "Oregon", "United States", 45.52, -122.68);

    [Theory]
    [InlineData(typeof(SaveWeatherPlaceResult), typeof(Module.SaveWeatherPlaceResult))]
    [InlineData(typeof(TemperatureUnit), typeof(Module.TemperatureUnit))]
    [InlineData(typeof(RadarCoverage), typeof(Module.RadarCoverage))]
    [InlineData(typeof(RadarFrameState), typeof(Module.RadarFrameState))]
    [InlineData(typeof(AlertCoverage), typeof(Module.AlertCoverage))]
    [InlineData(typeof(AlertSeverity), typeof(Module.AlertSeverity))]
    public void PaneEnumsMatchTheModuleValueForValue(Type pane, Type module) =>
        Assert.Equal(Enum.GetValues(module).Cast<object>().Select(value => (Convert.ToInt32(value), value.ToString())),
            Enum.GetValues(pane).Cast<object>().Select(value => (Convert.ToInt32(value), value.ToString())));

    [Fact]
    public async Task ProviderReportsAndFailuresReachThePaneUnchanged()
    {
        var (inputs, places, weather, radar, alerts, _) = Inputs();
        var link = new Uri("https://www.weather.gov/pqr/");
        alerts.ReadAlertsAsync(45.52, -122.68, default).Returns(new Module.AlertReport(Now, Module.AlertCoverage.Covered,
            [new("a", "Winter Storm Warning", Module.AlertSeverity.Severe, "Snow", "Multnomah", Now, Now.AddHours(1), null,
                "NWS Portland OR", link, "Heavy snow.", "Avoid travel.")]));
        radar.ReadRadarAsync(45.52, -122.68, default).Returns(new Module.RadarReport(Now, Module.RadarCoverage.Covered,
            [new(Now, Module.RadarFrameState.Unavailable, null)], "data:image/png;base64,base"));
        weather.ReadWeatherAsync(45.52, -122.68, default).Returns(new Module.WeatherReport(Now,
            new(Now, 8, null, 10, 90, 0),
            new(TimeZoneInfo.Utc, [new(Now, 8, 20, 10, null)], [new(new(2026, 12, 22), 9, 2, 40, 12, 30, Now, null)])));
        places.ReadUnitAsync(default).Returns(Module.TemperatureUnit.Fahrenheit);

        Assert.Equal(new WeatherAlert("a", "Winter Storm Warning", AlertSeverity.Severe, "Snow", "Multnomah", Now,
            Now.AddHours(1), null, "NWS Portland OR", link, "Heavy snow.", "Avoid travel."),
            Assert.Single((await inputs.ReadAlertsAsync(Oregon, default)).Alerts));
        var radarReport = await inputs.ReadRadarAsync(Oregon, default);
        Assert.Equal((RadarCoverage.Covered, "data:image/png;base64,base"), (radarReport.Coverage, radarReport.BaseMap));
        Assert.Equal(new RadarFrame(Now, RadarFrameState.Unavailable, null), Assert.Single(radarReport.Frames));
        var report = await inputs.ReadWeatherAsync(Oregon, default);
        Assert.Equal(new CurrentWeather(Now, 8, null, 10, 90, 0), report.Current);
        Assert.Equal(new HourlyForecast(Now, 8, 20, 10, null), Assert.Single(report.Forecast!.Hours));
        Assert.Equal(new DailyForecast(new(2026, 12, 22), 9, 2, 40, 12, 30, Now, null), Assert.Single(report.Forecast.Days));
        Assert.Equal(TemperatureUnit.Fahrenheit, await inputs.ReadUnitAsync(default));

        weather.ReadWeatherAsync(default, default, default).ReturnsForAnyArgs<Module.WeatherReport>(_ => throw new Module.WeatherUnavailableException());
        weather.SearchAsync(default!, default).ReturnsForAnyArgs<IReadOnlyList<Module.WeatherLocation>>(_ => throw new Module.WeatherUnavailableException());
        radar.ReadRadarAsync(default, default, default).ReturnsForAnyArgs<Module.RadarReport>(_ => throw new Module.RadarUnavailableException());
        alerts.ReadAlertsAsync(default, default, default).ReturnsForAnyArgs<Module.AlertReport>(_ => throw new Module.AlertsUnavailableException());
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => inputs.ReadWeatherAsync(Oregon, default));
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => inputs.SearchAsync("Portland", default));
        await Assert.ThrowsAsync<RadarUnavailableException>(() => inputs.ReadRadarAsync(Oregon, default));
        await Assert.ThrowsAsync<AlertsUnavailableException>(() => inputs.ReadAlertsAsync(Oregon, default));
    }

    [Fact]
    public async Task SavedPlaceChangesNotifyTheOwnerOnlyWhenTheyChangeSomething()
    {
        var (inputs, places, _, _, _, changes) = Inputs();
        var saved = new Module.WeatherLocation(1, "Portland", "Oregon", "United States", 45.52, -122.68);
        places.SaveAsync(saved, default).Returns(Module.SaveWeatherPlaceResult.Saved, Module.SaveWeatherPlaceResult.AlreadySaved);
        places.ListAsync(default).Returns([new(saved, "Home", true)]);

        Assert.Equal(SaveWeatherPlaceResult.Saved, await inputs.SaveAsync(Oregon, default));
        Assert.Equal(SaveWeatherPlaceResult.AlreadySaved, await inputs.SaveAsync(Oregon, default));
        Assert.False(await inputs.RemoveAsync(2, default));
        Assert.Equal([new SavedWeatherPlace(Oregon, "Home", true)], await inputs.ListAsync(default));

        changes.Received(1).Publish(Owner, WeatherPaneView.SavedPlacesChanged);
        changes.ReceivedWithAnyArgs(1).Publish(default, default!);
    }

    private static readonly Guid Owner = Guid.Parse("6d1c9a39-bc64-4a5f-9b4d-0b8b9ad3a1c2");

    private static (WeatherPaneInputs, Module.IWeatherPlaces, Module.IWeatherProvider, Module.IRadarProvider,
        Module.IAlertProvider, IOwnerChangePublisher) Inputs()
    {
        var places = Substitute.For<Module.IWeatherPlaces>();
        var weather = Substitute.For<Module.IWeatherProvider>();
        var radar = Substitute.For<Module.IRadarProvider>();
        var alerts = Substitute.For<Module.IAlertProvider>();
        var changes = Substitute.For<IOwnerChangePublisher>();
        return (new(places, weather, radar, alerts, new TestCurrentUser(Owner), changes), places, weather, radar, alerts, changes);
    }
}
