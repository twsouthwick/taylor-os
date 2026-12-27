using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using Module = TayOs.Weather;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class WeatherPaneSourceTests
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
    public async Task PlaceFeatureReportsAndFailuresReachThePaneUnchanged()
    {
        var (inputs, places, search, place, _) = Inputs();
        var weather = Substitute.For<Module.IForecastFeature>();
        var radar = Substitute.For<Module.IRadarFeature>();
        var alerts = Substitute.For<Module.IAlertFeature>();
        place.Features.Set(weather);
        place.Features.Set(radar);
        place.Features.Set(alerts);
        var link = new Uri("https://www.weather.gov/pqr/");
        alerts.ReadAlertsAsync(default).Returns(new Module.AlertReport(Now, Module.AlertCoverage.Covered,
            [new("a", "Winter Storm Warning", Module.AlertSeverity.Severe, "Snow", "Multnomah", Now, Now.AddHours(1), null,
                "NWS Portland OR", link, "Heavy snow.", "Avoid travel.")]));
        radar.ReadRadarAsync(default).Returns(new Module.RadarReport(Now, Module.RadarCoverage.Covered,
            [new(Now, Module.RadarFrameState.Unavailable, null)], "/weather/radar/images/base"));
        weather.ReadWeatherAsync(default).Returns(new Module.WeatherReport(Now,
            new(Now, 8, null, 10, 90, 0) { Condition = Module.WeatherCondition.Clear, IsDay = true },
            new(TimeZoneInfo.Utc, [new(Now, 8, 20, 10, null) { Condition = Module.WeatherCondition.Fog, IsDay = false }],
                [new(new(2026, 12, 22), 9, 2, 40, 12, 30, Now, null) { Condition = Module.WeatherCondition.Rain }])));
        places.ReadUnitAsync(default).Returns(Module.TemperatureUnit.Fahrenheit);

        Assert.Equal(new WeatherAlert("a", "Winter Storm Warning", AlertSeverity.Severe, "Snow", "Multnomah", Now,
            Now.AddHours(1), null, "NWS Portland OR", link, "Heavy snow.", "Avoid travel."),
            Assert.Single((await inputs.ReadAlertsAsync(Oregon, default)).Alerts));
        var radarReport = await inputs.ReadRadarAsync(Oregon, default);
        Assert.Equal((RadarCoverage.Covered, "/weather/radar/images/base"), (radarReport.Coverage, radarReport.BaseMap));
        Assert.Equal(new RadarFrame(Now, RadarFrameState.Unavailable, null), Assert.Single(radarReport.Frames));
        weather.Credit.Returns(new TayOs.Services.Weather.WeatherCredit("Example", "https://example.com/", "CC0", "https://example.com/cc0"));
        var report = await inputs.ReadWeatherAsync(Oregon, default);
        Assert.Equal(new WeatherCredit("Example", "https://example.com/", "CC0", "https://example.com/cc0"), report.Credit);
        Assert.Equal(new CurrentWeather(Now, 8, null, 10, 90, 0)
        {
            Condition = Module.WeatherCondition.Clear,
            IsDay = true,
        }, report.Current);
        Assert.Equal(new HourlyForecast(Now, 8, 20, 10, null)
        {
            Condition = Module.WeatherCondition.Fog,
            IsDay = false,
        }, Assert.Single(report.Forecast!.Hours));
        Assert.Equal(new DailyForecast(new(2026, 12, 22), 9, 2, 40, 12, 30, Now, null) { Condition = Module.WeatherCondition.Rain },
            Assert.Single(report.Forecast.Days));
        Assert.Equal(TemperatureUnit.Fahrenheit, await inputs.ReadUnitAsync(default));

        weather.ReadWeatherAsync(default).ReturnsForAnyArgs<Module.WeatherReport>(_ => throw new Module.WeatherUnavailableException());
        search.SearchAsync(default!, default!, default).ReturnsForAnyArgs<IReadOnlyList<Module.WeatherLocation>>(_ => throw new Module.WeatherUnavailableException());
        radar.ReadRadarAsync(default).ReturnsForAnyArgs<Module.RadarReport>(_ => throw new Module.RadarUnavailableException());
        alerts.ReadAlertsAsync(default).ReturnsForAnyArgs<Module.AlertReport>(_ => throw new Module.AlertsUnavailableException());
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => inputs.ReadWeatherAsync(Oregon, default));
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => inputs.SearchAsync("Portland", default));
        await Assert.ThrowsAsync<RadarUnavailableException>(() => inputs.ReadRadarAsync(Oregon, default));
        await Assert.ThrowsAsync<AlertsUnavailableException>(() => inputs.ReadAlertsAsync(Oregon, default));
    }

    [Fact]
    public async Task SearchDistinguishesProviderOptOutFromAnOutage()
    {
        var (inputs, _, search, _, _) = Inputs();
        var disabled = new ProviderDisabledException("Example weather provider");
        search.SearchAsync(default!, default!, default).ReturnsForAnyArgs<IReadOnlyList<Module.WeatherLocation>>(_ => throw disabled);
        Assert.Same(disabled, await Assert.ThrowsAsync<ProviderDisabledException>(() => inputs.SearchAsync("Portland", default)));
    }

    [Fact]
    public async Task APlaceWithoutRadarOrAlertsIsNotCoveredAndWithoutAForecastIsUnavailable()
    {
        var (inputs, _, _, _, _) = Inputs();

        var radar = await inputs.ReadRadarAsync(Oregon, default);
        Assert.Equal((Now, RadarCoverage.NotCovered, (string?)null), (radar.RetrievedAt, radar.Coverage, radar.BaseMap));
        Assert.Empty(radar.Frames);
        var alerts = await inputs.ReadAlertsAsync(Oregon, default);
        Assert.Equal((Now, AlertCoverage.NotCovered), (alerts.RetrievedAt, alerts.Coverage));
        Assert.Empty(alerts.Alerts);
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => inputs.ReadWeatherAsync(Oregon, default));
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => inputs.ReadWeatherAsync(Oregon with { Id = 2 }, default));
    }

    [Fact]
    public async Task LatestReadingsReachThePaneWithoutAProviderCallAndMissingFeaturesAreNotCovered()
    {
        var (inputs, _, _, place, _) = Inputs();
        var forecast = Substitute.For<Module.IForecastFeature>();
        forecast.Credit.Returns(new TayOs.Services.Weather.WeatherCredit("Example", "https://example.com/", "CC0", "https://example.com/cc0"));
        var latest = Substitute.For<Module.ILatestWeatherFeature>();
        place.Features.Set(forecast);
        place.Features.Set(latest);
        latest.Read().Returns(new Module.LatestWeather { Weather = new(Now, new(Now, 8, null, 10, 90, 0), null), AlertsFailed = true });

        var readings = await inputs.ReadLatestAsync(Oregon, default);

        Assert.Equal((Now, 8), (readings.Weather!.RetrievedAt, readings.Weather.Current!.Temperature));
        Assert.Null(readings.Weather.Current.Condition);
        Assert.Null(readings.Weather.Current.IsDay);
        Assert.Equal("Example", readings.Weather.Credit!.Source);
        Assert.Equal(AlertCoverage.NotCovered, readings.Alerts!.Coverage);
        Assert.Equal(RadarCoverage.NotCovered, readings.Radar!.Coverage);
        await forecast.DidNotReceiveWithAnyArgs().ReadWeatherAsync(default);
        // An unchanged reading maps to the same pane report.
        Assert.Same(readings.Weather, (await inputs.ReadLatestAsync(Oregon, default)).Weather);
        Assert.Equal(PlaceReadings.None, await inputs.ReadLatestAsync(Oregon with { Id = 2 }, default));
    }

    [Fact]
    public async Task SavedPlacesThatCantLoadAreUnavailableAndCancellationPropagates()
    {
        var (inputs, _, _, _, _) = Inputs(new InvalidOperationException("database down"));

        await Assert.ThrowsAsync<WeatherUnavailableException>(() => inputs.ReadWeatherAsync(Oregon, default));
        await Assert.ThrowsAsync<RadarUnavailableException>(() => inputs.ReadRadarAsync(Oregon, default));
        await Assert.ThrowsAsync<AlertsUnavailableException>(() => inputs.ReadAlertsAsync(Oregon, default));

        var (cancelled, _, _, _, _) = Inputs(new OperationCanceledException());
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.ReadWeatherAsync(Oregon, default));
    }

    [Fact]
    public async Task SavedPlaceChangesNotifyTheOwnerOnlyWhenTheyChangeSomething()
    {
        var (inputs, places, _, _, changes) = Inputs();
        var saved = new Module.WeatherLocation(1, "Portland", "Oregon", "United States", 45.52, -122.68);
        places.SaveAsync(saved, default).Returns(Module.SaveWeatherPlaceResult.SavedAsDefault, Module.SaveWeatherPlaceResult.AlreadySaved);
        places.ListAsync(default).Returns([new(saved, "Home", true)]);

        Assert.Equal(SaveWeatherPlaceResult.SavedAsDefault, await inputs.SaveAsync(Oregon, default));
        Assert.Equal(SaveWeatherPlaceResult.AlreadySaved, await inputs.SaveAsync(Oregon, default));
        Assert.False(await inputs.RemoveAsync(2, default));
        Assert.Equal([new SavedWeatherPlace(Oregon, "Home", true)], await inputs.ListAsync(default));

        changes.Received(1).Publish(Owner, WeatherPaneView.SavedPlacesChanged);
        changes.ReceivedWithAnyArgs(1).Publish(default, default!);
    }

    [Fact]
    public async Task AdditionalPlaceHostsAppearInWeatherButNotInSavedPlaceSettings()
    {
        var sample = Substitute.For<Module.IWeatherPlace>();
        sample.Name.Returns("Fixture Place");
        var (inputs, places, _, _, _) = Inputs(additionalPlace: sample);
        var saved = new Module.WeatherLocation(1, "Portland", "Oregon", "United States", 45.52, -122.68);
        places.ListAsync(default).Returns([new(saved, "Home", true)]);

        var home = new SavedWeatherPlace(Oregon, "Home", true);
        Assert.Equal([home, new(new(0, "Fixture Place", null, null, 0, 0), null, false)], await inputs.ListAsync(default));
        Assert.Equal([home], await ((IWeatherSettingsInputs)inputs).ListAsync(default));
    }

    private static readonly Guid Owner = Guid.Parse("6d1c9a39-bc64-4a5f-9b4d-0b8b9ad3a1c2");

    private static (WeatherPaneSource, Module.IWeatherPlaces, Module.IWeatherPlaceSearch, Module.IWeatherPlace,
        IOwnerChangePublisher) Inputs(Exception? loadFailure = null, Module.IWeatherPlace? additionalPlace = null)
    {
        var places = Substitute.For<Module.IWeatherPlaces>();
        var search = Substitute.For<Module.IWeatherPlaceSearch>();
        var place = Substitute.For<Module.IWeatherPlace>();
        place.Id.Returns(Oregon.Id);
        place.Features.Returns(new FeatureCollection());
        var saved = Substitute.For<Module.IUserWeatherPlaces>();
        saved.ListAsync(Arg.Any<CancellationToken>()).Returns(additionalPlace is null ? [place] : [place, additionalPlace]);
        saved.GetAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((Module.IWeatherPlace?)null);
        saved.GetAsync(Oregon.Id, Arg.Any<CancellationToken>()).Returns(place);
        if (loadFailure is not null)
            saved.GetAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns<Module.IWeatherPlace?>(_ => throw loadFailure);
        var failures = Substitute.For<IPaneFailures>();
        failures.IsSavedDataUnavailable(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is InvalidOperationException);
        var owner = Substitute.For<ITayOsUser>();
        owner.Id.Returns(Owner);
        owner.Features.Returns(new FeatureCollection());
        owner.Features.Set(saved);
        owner.Features.Set(places);
        var changes = Substitute.For<IOwnerChangePublisher>();
        return (new(search, owner, changes, new FakeTimeProvider(Now), failures), places, search, place,
            changes);
    }
}
