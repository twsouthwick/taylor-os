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
    public void PaneEnumsMatchTheModuleValueForValue(Type pane, Type module)
    {
        // Arrange
        var expected = EnumValues(module);

        // Act
        var actual = EnumValues(pane);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task PlaceAlertsReachThePaneUnchanged()
    {
        // Arrange
        var (inputs, _) = PlaceWithFeatures();

        // Act
        var report = await inputs.ReadAlertsAsync(Oregon, default);

        // Assert
        Assert.Equal(new WeatherAlert("a", "Winter Storm Warning", AlertSeverity.Severe, "Snow", "Multnomah", Now,
            Now.AddHours(1), null, "NWS Portland OR", AlertLink, "Heavy snow.", "Avoid travel."),
            Assert.Single(report.Alerts));
    }

    [Fact]
    public async Task PlaceRadarReachesThePaneUnchanged()
    {
        // Arrange
        var (inputs, _) = PlaceWithFeatures();

        // Act
        var radarReport = await inputs.ReadRadarAsync(Oregon, default);

        // Assert
        Assert.Equal((RadarCoverage.Covered, "/weather/radar/images/base"), (radarReport.Coverage, radarReport.BaseMap));
        Assert.Equal(new RadarFrame(Now, RadarFrameState.Unavailable, null), Assert.Single(radarReport.Frames));
    }

    [Fact]
    public async Task PlaceForecastAndItsCreditReachThePaneUnchanged()
    {
        // Arrange
        var (inputs, _) = PlaceWithFeatures();

        // Act
        var report = await inputs.ReadWeatherAsync(Oregon, default);

        // Assert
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
    }

    [Fact]
    public async Task TheSavedTemperatureUnitReachesThePaneUnchanged()
    {
        // Arrange
        var (inputs, _) = PlaceWithFeatures();

        // Act
        var unit = await inputs.ReadUnitAsync(default);

        // Assert
        Assert.Equal(TemperatureUnit.Fahrenheit, unit);
    }

    [Theory]
    [InlineData("weather", typeof(WeatherUnavailableException))]
    [InlineData("search", typeof(WeatherUnavailableException))]
    [InlineData("radar", typeof(RadarUnavailableException))]
    [InlineData("alerts", typeof(AlertsUnavailableException))]
    public async Task PlaceFeatureFailuresReachThePaneAsPaneExceptions(string read, Type expected)
    {
        // Arrange
        var (inputs, features) = PlaceWithFeatures();
        features.Weather.ReadWeatherAsync(default).ReturnsForAnyArgs<Module.WeatherReport>(_ => throw new Module.WeatherUnavailableException());
        features.Search.SearchAsync(default!, default!, default).ReturnsForAnyArgs<IReadOnlyList<Module.WeatherLocation>>(_ => throw new Module.WeatherUnavailableException());
        features.Radar.ReadRadarAsync(default).ReturnsForAnyArgs<Module.RadarReport>(_ => throw new Module.RadarUnavailableException());
        features.Alerts.ReadAlertsAsync(default).ReturnsForAnyArgs<Module.AlertReport>(_ => throw new Module.AlertsUnavailableException());
        Func<Task> call = read switch
        {
            "weather" => () => inputs.ReadWeatherAsync(Oregon, default),
            "search" => () => inputs.SearchAsync("Portland", default),
            "radar" => () => inputs.ReadRadarAsync(Oregon, default),
            _ => () => inputs.ReadAlertsAsync(Oregon, default),
        };

        // Act
        var failure = await Record.ExceptionAsync(call);

        // Assert
        Assert.IsType(expected, failure);
    }

    [Fact]
    public async Task SearchDistinguishesProviderOptOutFromAnOutage()
    {
        // Arrange
        var (inputs, _, search, _, _) = Inputs();
        var disabled = new ProviderDisabledException("Example weather provider");
        search.SearchAsync(default!, default!, default).ReturnsForAnyArgs<IReadOnlyList<Module.WeatherLocation>>(_ => throw disabled);

        // Act
        var failure = await Record.ExceptionAsync(() => inputs.SearchAsync("Portland", default));

        // Assert
        Assert.Same(disabled, failure);
    }

    [Fact]
    public async Task APlaceWithoutRadarIsNotCovered()
    {
        // Arrange
        var (inputs, _, _, _, _) = Inputs();

        // Act
        var radar = await inputs.ReadRadarAsync(Oregon, default);

        // Assert
        Assert.Equal((Now, RadarCoverage.NotCovered, (string?)null), (radar.RetrievedAt, radar.Coverage, radar.BaseMap));
        Assert.Empty(radar.Frames);
    }

    [Fact]
    public async Task APlaceWithoutAlertsIsNotCovered()
    {
        // Arrange
        var (inputs, _, _, _, _) = Inputs();

        // Act
        var alerts = await inputs.ReadAlertsAsync(Oregon, default);

        // Assert
        Assert.Equal((Now, AlertCoverage.NotCovered), (alerts.RetrievedAt, alerts.Coverage));
        Assert.Empty(alerts.Alerts);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task APlaceWithoutAForecastOrAnUnknownPlaceIsUnavailable(long id)
    {
        // Arrange
        var (inputs, _, _, _, _) = Inputs();

        // Act & Assert
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => inputs.ReadWeatherAsync(Oregon with { Id = id }, default));
    }

    [Fact]
    public async Task LatestReadingsReachThePaneWithoutAProviderCallAndMissingFeaturesAreNotCovered()
    {
        // Arrange
        var (inputs, forecast) = LatestPlace();

        // Act
        var readings = await inputs.ReadLatestAsync(Oregon, default);

        // Assert
        Assert.Equal((Now, 8), (readings.Weather!.RetrievedAt, readings.Weather.Current!.Temperature));
        Assert.Null(readings.Weather.Current.Condition);
        Assert.Null(readings.Weather.Current.IsDay);
        Assert.Equal("Example", readings.Weather.Credit!.Source);
        Assert.Equal(AlertCoverage.NotCovered, readings.Alerts!.Coverage);
        Assert.Equal(RadarCoverage.NotCovered, readings.Radar!.Coverage);
        await forecast.DidNotReceiveWithAnyArgs().ReadWeatherAsync(default);
    }

    [Fact]
    public async Task AnUnchangedLatestReadingMapsToTheSamePaneReport()
    {
        // Arrange
        var (inputs, _) = LatestPlace();
        var first = await inputs.ReadLatestAsync(Oregon, default);

        // Act
        var second = await inputs.ReadLatestAsync(Oregon, default);

        // Assert
        Assert.Same(first.Weather, second.Weather);
    }

    [Fact]
    public async Task AnUnknownPlaceHasNoLatestReadings()
    {
        // Arrange
        var (inputs, _) = LatestPlace();

        // Act
        var readings = await inputs.ReadLatestAsync(Oregon with { Id = 2 }, default);

        // Assert
        Assert.Equal(PlaceReadings.None, readings);
    }

    [Theory]
    [InlineData("weather", typeof(WeatherUnavailableException))]
    [InlineData("radar", typeof(RadarUnavailableException))]
    [InlineData("alerts", typeof(AlertsUnavailableException))]
    public async Task SavedPlacesThatCantLoadAreUnavailable(string read, Type expected)
    {
        // Arrange
        var (inputs, _, _, _, _) = Inputs(new InvalidOperationException("database down"));
        Func<Task> call = read switch
        {
            "weather" => () => inputs.ReadWeatherAsync(Oregon, default),
            "radar" => () => inputs.ReadRadarAsync(Oregon, default),
            _ => () => inputs.ReadAlertsAsync(Oregon, default),
        };

        // Act
        var failure = await Record.ExceptionAsync(call);

        // Assert
        Assert.IsType(expected, failure);
    }

    [Fact]
    public async Task CancellationWhileLoadingASavedPlacePropagates()
    {
        // Arrange
        var (cancelled, _, _, _, _) = Inputs(new OperationCanceledException());

        // Act & Assert
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.ReadWeatherAsync(Oregon, default));
    }

    [Fact]
    public async Task SavingANewPlaceNotifiesTheOwnerOnce()
    {
        // Arrange
        var (inputs, places, _, _, changes) = Inputs();
        places.SaveAsync(SavedOregon, default).Returns(Module.SaveWeatherPlaceResult.SavedAsDefault);

        // Act
        var result = await inputs.SaveAsync(Oregon, default);

        // Assert
        Assert.Equal(SaveWeatherPlaceResult.SavedAsDefault, result);
        changes.Received(1).Publish(Owner, WeatherPaneView.SavedPlacesChanged);
        changes.ReceivedWithAnyArgs(1).Publish(default, default!);
    }

    [Fact]
    public async Task SavingAnAlreadySavedPlaceDoesNotNotifyTheOwner()
    {
        // Arrange
        var (inputs, places, _, _, changes) = Inputs();
        places.SaveAsync(SavedOregon, default).Returns(Module.SaveWeatherPlaceResult.AlreadySaved);

        // Act
        var result = await inputs.SaveAsync(Oregon, default);

        // Assert
        Assert.Equal(SaveWeatherPlaceResult.AlreadySaved, result);
        changes.DidNotReceiveWithAnyArgs().Publish(default, default!);
    }

    [Fact]
    public async Task RemovingAnUnsavedPlaceDoesNotNotifyTheOwner()
    {
        // Arrange
        var (inputs, _, _, _, changes) = Inputs();

        // Act
        var removed = await inputs.RemoveAsync(2, default);

        // Assert
        Assert.False(removed);
        changes.DidNotReceiveWithAnyArgs().Publish(default, default!);
    }

    [Fact]
    public async Task ListingSavedPlacesMapsThemWithoutNotifyingTheOwner()
    {
        // Arrange
        var (inputs, places, _, _, changes) = Inputs();
        places.ListAsync(default).Returns([new(SavedOregon, "Home", true)]);

        // Act
        var saved = await inputs.ListAsync(default);

        // Assert
        Assert.Equal([new SavedWeatherPlace(Oregon, "Home", true)], saved);
        changes.DidNotReceiveWithAnyArgs().Publish(default, default!);
    }

    [Fact]
    public async Task AdditionalPlaceHostsAppearInWeather()
    {
        // Arrange
        var inputs = WithAdditionalPlace();

        // Act
        var places = await inputs.ListAsync(default);

        // Assert
        Assert.Equal([new SavedWeatherPlace(Oregon, "Home", true), new(new(0, "Fixture Place", null, null, 0, 0), null, false)], places);
    }

    [Fact]
    public async Task AdditionalPlaceHostsDoNotAppearInSavedPlaceSettings()
    {
        // Arrange
        IWeatherSettingsInputs settings = WithAdditionalPlace();

        // Act
        var places = await settings.ListAsync(default);

        // Assert
        Assert.Equal([new SavedWeatherPlace(Oregon, "Home", true)], places);
    }

    private static readonly Uri AlertLink = new("https://www.weather.gov/pqr/");
    private static readonly Module.WeatherLocation SavedOregon = new(1, "Portland", "Oregon", "United States", 45.52, -122.68);

    private static IEnumerable<(int, string?)> EnumValues(Type type) =>
        Enum.GetValues(type).Cast<object>().Select(value => (Convert.ToInt32(value), value.ToString())).ToList();

    private sealed record PlaceFeatures(Module.IForecastFeature Weather, Module.IRadarFeature Radar, Module.IAlertFeature Alerts,
        Module.IWeatherPlaceSearch Search);

    private static (WeatherPaneSource Inputs, PlaceFeatures Features) PlaceWithFeatures()
    {
        var (inputs, places, search, place, _) = Inputs();
        var weather = Substitute.For<Module.IForecastFeature>();
        var radar = Substitute.For<Module.IRadarFeature>();
        var alerts = Substitute.For<Module.IAlertFeature>();
        place.Features.Set(weather);
        place.Features.Set(radar);
        place.Features.Set(alerts);
        alerts.ReadAlertsAsync(default).Returns(new Module.AlertReport(Now, Module.AlertCoverage.Covered,
            [new("a", "Winter Storm Warning", Module.AlertSeverity.Severe, "Snow", "Multnomah", Now, Now.AddHours(1), null,
                "NWS Portland OR", AlertLink, "Heavy snow.", "Avoid travel.")]));
        radar.ReadRadarAsync(default).Returns(new Module.RadarReport(Now, Module.RadarCoverage.Covered,
            [new(Now, Module.RadarFrameState.Unavailable, null)], "/weather/radar/images/base"));
        weather.ReadWeatherAsync(default).Returns(new Module.WeatherReport(Now,
            new(Now, 8, null, 10, 90, 0) { Condition = Module.WeatherCondition.Clear, IsDay = true },
            new(TimeZoneInfo.Utc, [new(Now, 8, 20, 10, null) { Condition = Module.WeatherCondition.Fog, IsDay = false }],
                [new(new(2026, 12, 22), 9, 2, 40, 12, 30, Now, null) { Condition = Module.WeatherCondition.Rain }])));
        weather.Credit.Returns(new TayOs.Services.Weather.WeatherCredit("Example", "https://example.com/", "CC0", "https://example.com/cc0"));
        places.ReadUnitAsync(default).Returns(Module.TemperatureUnit.Fahrenheit);
        return (inputs, new(weather, radar, alerts, search));
    }

    private static (WeatherPaneSource Inputs, Module.IForecastFeature Forecast) LatestPlace()
    {
        var (inputs, _, _, place, _) = Inputs();
        var forecast = Substitute.For<Module.IForecastFeature>();
        forecast.Credit.Returns(new TayOs.Services.Weather.WeatherCredit("Example", "https://example.com/", "CC0", "https://example.com/cc0"));
        var latest = Substitute.For<Module.ILatestWeatherFeature>();
        place.Features.Set(forecast);
        place.Features.Set(latest);
        latest.Read().Returns(new Module.LatestWeather { Weather = new(Now, new(Now, 8, null, 10, 90, 0), null), AlertsFailed = true });
        return (inputs, forecast);
    }

    private static WeatherPaneSource WithAdditionalPlace()
    {
        var sample = Substitute.For<Module.IWeatherPlace>();
        sample.Name.Returns("Fixture Place");
        var (inputs, places, _, _, _) = Inputs(additionalPlace: sample);
        places.ListAsync(default).Returns([new(SavedOregon, "Home", true)]);
        return inputs;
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
