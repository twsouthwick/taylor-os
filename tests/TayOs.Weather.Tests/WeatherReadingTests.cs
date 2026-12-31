using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;
using Xunit;

namespace TayOs.Weather.Tests;

[Trait("Category", "Unit")]
public sealed class WeatherReadingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    private static readonly WeatherLocation Oregon = new(1, "Portland", "Oregon", "United States", 45.52, -122.68);
    private static readonly WeatherLocation Leeds = new(2, "Leeds", "England", "United Kingdom", 53.8, -1.55);

    [Fact]
    public async Task ASavedPlaceStartsWithoutReadings()
    {
        // Arrange
        await using var root = Build(new FakeProviders(), new FakePlaces([new(Oregon, null, true)]));
        var place = await SavedPlaceAsync(root);

        // Act
        var latest = place.Features.GetRequiredFeature<ILatestWeatherFeature>().Read();

        // Assert
        Assert.Equal(LatestWeather.None, latest);
    }

    [Fact]
    public async Task AForecastReadOnASavedPlaceBecomesItsLatestWeather()
    {
        // Arrange
        await using var root = Build(new FakeProviders(), new FakePlaces([new(Oregon, null, true)]));
        var place = await SavedPlaceAsync(root);

        // Act
        var report = await place.Features.GetRequiredFeature<IForecastFeature>().ReadWeatherAsync(default);

        // Assert
        var latest = place.Features.GetRequiredFeature<ILatestWeatherFeature>().Read();
        Assert.Same(report, latest.Weather);
        Assert.Null(latest.Radar);
    }

    [Fact]
    public async Task AnAlertReadOnASavedPlaceBecomesItsLatestAlerts()
    {
        // Arrange
        await using var root = Build(new FakeProviders(), new FakePlaces([new(Oregon, null, true)]));
        var place = await SavedPlaceAsync(root);

        // Act
        var alerts = await place.Features.GetRequiredFeature<IAlertFeature>().ReadAlertsAsync(default);

        // Assert
        var latest = place.Features.GetRequiredFeature<ILatestWeatherFeature>().Read();
        Assert.Same(alerts, latest.Alerts);
        Assert.Null(latest.Radar);
    }

    [Fact]
    public async Task AFailedForecastReadKeepsTheLastReportAndMarksOnlyTheForecastFailed()
    {
        // Arrange
        var providers = new FakeProviders();
        await using var root = Build(providers, new FakePlaces([new(Oregon, null, true)]));
        var place = await SavedPlaceAsync(root);
        var forecast = place.Features.GetRequiredFeature<IForecastFeature>();
        var report = await forecast.ReadWeatherAsync(default);
        await place.Features.GetRequiredFeature<IAlertFeature>().ReadAlertsAsync(default);
        providers.Fail = true;

        // Act
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => forecast.ReadWeatherAsync(default));

        // Assert
        var latest = place.Features.GetRequiredFeature<ILatestWeatherFeature>().Read();
        Assert.Equal((report, true), (latest.Weather, latest.WeatherFailed));
        Assert.False(latest.AlertsFailed);
    }

    [Fact]
    public async Task AnotherOwnersPlaceWithTheSameIdHasItsOwnReadings()
    {
        // Arrange
        await using var root = Build(new FakeProviders(), new FakePlaces([new(Oregon, null, true)]));
        var place = await SavedPlaceAsync(root);
        await place.Features.GetRequiredFeature<IForecastFeature>().ReadWeatherAsync(default);

        // Act
        var other = await SavedPlaceAsync(root);

        // Assert
        Assert.Equal(LatestWeather.None, other.Features.GetRequiredFeature<ILatestWeatherFeature>().Read());
    }

    [Theory]
    [InlineData(59, true)]
    [InlineData(61, false)]
    public async Task AnHourOldRadarReadingIsNoLongerServed(int minutes, bool served)
    {
        // Arrange
        var clock = new FixedClock();
        await using var root = Build(new FakeProviders(), new FakePlaces([new(Oregon, null, true)]), clock: clock);
        var place = await SavedPlaceAsync(root);
        await place.Features.GetRequiredFeature<IRadarFeature>().ReadRadarAsync(default);
        await place.Features.GetRequiredFeature<IForecastFeature>().ReadWeatherAsync(default);
        clock.At = Now.AddMinutes(minutes);

        // Act
        var latest = place.Features.GetRequiredFeature<ILatestWeatherFeature>().Read();

        // Assert
        Assert.Equal(served, latest.Radar is not null);
        Assert.NotNull(latest.Weather);
    }

    [Fact]
    public async Task ARefreshReadsEveryPlaceAndTellsTheOwnerAsEachFinishes()
    {
        // Arrange
        var providers = new FakeProviders();
        var changes = new Publisher();
        await using var root = Build(providers, new FakePlaces([new(Oregon, null, true), new(Leeds, null, false)]), changes);
        await using var user = await WeatherTestUser.OpenAsync(root);
        var context = new TestJobContext(user);

        // Act
        var outcome = await RunAsync(user, context);

        // Assert
        Assert.Equal("Refreshed weather for 2 places.", outcome.Message);
        Assert.Equal((4, 0), (outcome.Result.SuccessfulSteps, outcome.Result.FailedSteps));
        Assert.Equal([(user.Id, WeatherChangeTopics.Readings), (user.Id, WeatherChangeTopics.Readings)], changes.Published);
        Assert.Equal(["Refreshed 1 of 2 places."], context.Messages);
        var places = await user.WeatherPlaces.ListAsync(default);
        Assert.All(places, place => Assert.NotNull(place.Features.GetRequiredFeature<ILatestWeatherFeature>().Read().Weather));
        // Leeds is outside NWS coverage, so the refresh reads only its forecast.
        Assert.Equal([Oregon.Id, Oregon.Id, Oregon.Id, Leeds.Id], providers.Reads.Order());
    }

    [Fact]
    public async Task AnActiveRefreshIncludesAPlaceSavedWhileTheFirstForecastIsBlocked()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providers = new FakeProviders
        {
            BeforeForecast = id =>
            {
                if (id != Oregon.Id) return Task.CompletedTask;
                started.SetResult();
                return release.Task;
            },
        };
        var places = new FakePlaces([new(Oregon, null, true)]);
        var owner = new WeatherTestUser();
        await using var root = Build(providers, places, owner: owner);
        await using var user = await WeatherTestUser.OpenAsync(root);
        var refresh = RunAsync(user, new TestJobContext(user));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        places.Places = [.. places.Places, new(Leeds, null, false)];
        owner.PlacesChanged();
        release.SetResult();
        var outcome = await refresh;

        // Assert
        Assert.Equal("Refreshed weather for 2 places.", outcome.Message);
        Assert.Equal([Oregon.Id, Oregon.Id, Oregon.Id, Leeds.Id], providers.Reads.Order());
        var newPlace = await user.WeatherPlaces.GetAsync(Leeds.Id, default);
        Assert.NotNull(newPlace?.Features.GetRequiredFeature<ILatestWeatherFeature>().Read().Weather);
    }

    [Fact]
    public async Task ARefreshReportsPartialFailures()
    {
        // Arrange
        await using var root = Build(new FakeProviders { FailAlerts = true }, new FakePlaces([new(Oregon, null, true)]));
        await using var user = await WeatherTestUser.OpenAsync(root);

        // Act
        var outcome = await RunAsync(user, new TestJobContext(user));

        // Assert
        Assert.Equal("Refreshed weather for 1 place; 1 reading couldn't be updated.", outcome.Message);
    }

    [Fact]
    public async Task ARefreshRetriesWhenEveryReadFails()
    {
        // Arrange
        await using var root = Build(new FakeProviders { Fail = true }, new FakePlaces([new(Oregon, null, true)]));
        await using var user = await WeatherTestUser.OpenAsync(root);

        // Act & Assert
        await Assert.ThrowsAsync<TransientJobException>(() => RunAsync(user, new TestJobContext(user)));
    }

    [Fact]
    public async Task ARefreshSkipsUnconfiguredCompanionReadingsWithoutFailing()
    {
        // Arrange
        await using var root = Build(new FakeProviders { DisableNoaa = true }, new FakePlaces([new(Oregon, null, true)]));
        await using var user = await WeatherTestUser.OpenAsync(root);

        // Act
        var outcome = await RunAsync(user, new TestJobContext(user));

        // Assert
        Assert.Equal((1, 0), (outcome.Result.SuccessfulSteps, outcome.Result.FailedSteps));
        Assert.Equal("Refreshed weather for 1 place. NOAA is not configured in Weather places, so its readings were skipped.",
            outcome.Message);
        var latest = await LatestAsync(user);
        Assert.NotNull(latest.Weather);
        Assert.Equal((false, "NOAA"), (latest.AlertsFailed, latest.AlertsDisabled));
        Assert.Equal((false, "NOAA"), (latest.RadarFailed, latest.RadarDisabled));
    }

    [Fact]
    public async Task TurningTheCompanionProviderBackOnReplacesTheDisabledStateWithNewReadings()
    {
        // Arrange
        var providers = new FakeProviders { DisableNoaa = true };
        await using var root = Build(providers, new FakePlaces([new(Oregon, null, true)]));
        await using var user = await WeatherTestUser.OpenAsync(root);
        await RunAsync(user, new TestJobContext(user));
        providers.DisableNoaa = false;

        // Act
        await RunAsync(user, new TestJobContext(user));

        // Assert
        var latest = await LatestAsync(user);
        Assert.Equal((true, (string?)null), (latest.Alerts is not null, latest.AlertsDisabled));
    }

    [Fact]
    public async Task TurningTheCompanionProviderOffAgainDropsTheEarlierAlerts()
    {
        // Arrange
        var providers = new FakeProviders();
        await using var root = Build(providers, new FakePlaces([new(Oregon, null, true)]));
        await using var user = await WeatherTestUser.OpenAsync(root);
        await RunAsync(user, new TestJobContext(user));
        providers.DisableNoaa = true;

        // Act
        await RunAsync(user, new TestJobContext(user));

        // Assert
        var latest = await LatestAsync(user);
        Assert.Equal((null, "NOAA"), (latest.Alerts, latest.AlertsDisabled));
    }

    [Fact]
    public async Task AFailingEnabledProviderIsStillAFailureAlongsideASkippedOne()
    {
        // Arrange
        var providers = new FakeProviders { DisableNoaa = true, FailForecast = true };
        await using var root = Build(providers, new FakePlaces([new(Oregon, null, true)]));
        await using var user = await WeatherTestUser.OpenAsync(root);

        // Act & Assert
        await Assert.ThrowsAsync<TransientJobException>(() => RunAsync(user, new TestJobContext(user)));
    }

    [Fact]
    public async Task ARefreshWithEveryProviderOffRefreshesNothing()
    {
        // Arrange
        var providers = new FakeProviders { DisableNoaa = true, DisableForecast = true };
        await using var root = Build(providers, new FakePlaces([new(Oregon, null, true)]));
        await using var user = await WeatherTestUser.OpenAsync(root);

        // Act & Assert
        await Assert.ThrowsAsync<ProviderDisabledException>(() => RunAsync(user, new TestJobContext(user)));
    }

    [Fact]
    public async Task ARefreshWithNoSavedPlacesSucceedsWithoutReading()
    {
        // Arrange
        var providers = new FakeProviders();
        await using var root = Build(providers, new FakePlaces([]));
        await using var user = await WeatherTestUser.OpenAsync(root);

        // Act
        var outcome = await RunAsync(user, new TestJobContext(user));

        // Assert
        Assert.Equal("No saved places to refresh.", outcome.Message);
        Assert.Empty(providers.Reads);
    }

    [Theory]
    [InlineData(typeof(IForecastFeature), typeof(WeatherUnavailableException))]
    [InlineData(typeof(IAlertFeature), typeof(AlertsUnavailableException))]
    [InlineData(typeof(IRadarFeature), typeof(RadarUnavailableException))]
    public async Task APreviouslyBoundPlaceCannotReadAfterItsSavedConfigurationIsRemoved(Type feature, Type expected)
    {
        // Arrange
        var providers = new FakeProviders();
        var places = new FakePlaces([new(Oregon, null, true)]);
        await using var root = Build(providers, places);
        await using var user = await WeatherTestUser.OpenAsync(root);
        var features = Assert.Single(await user.WeatherPlaces.ListAsync(default)).Features;
        Func<Task> read = feature == typeof(IForecastFeature) ? () => features.GetRequiredFeature<IForecastFeature>().ReadWeatherAsync(default)
            : feature == typeof(IAlertFeature) ? () => features.GetRequiredFeature<IAlertFeature>().ReadAlertsAsync(default)
            : () => features.GetRequiredFeature<IRadarFeature>().ReadRadarAsync(default);
        places.Places = [];

        // Act
        var failure = await Record.ExceptionAsync(read);

        // Assert
        Assert.IsType(expected, failure);
        Assert.Empty(providers.Reads);
    }

    private static async Task<IWeatherPlace> SavedPlaceAsync(IServiceProvider root) =>
        Assert.Single(await (await OpenAsync(root)).WeatherPlaces.ListAsync(default));

    private static async Task<LatestWeather> LatestAsync(ITayOsUser user) =>
        Assert.Single(await user.WeatherPlaces.ListAsync(default)).Features.GetRequiredFeature<ILatestWeatherFeature>().Read();

    private static Task<JobOutcome> RunAsync(WeatherTestUser.OpenedUser user, JobContext context)
    {
        var scope = user.Services;
        var registration = scope.GetServices<JobRegistration>().Single(job => job.Kind == WeatherJobKinds.RefreshWeather);
        Assert.Equal(JobConnection.None, registration.Connection);
        var payload = registration.CreatePayload(new("id", WeatherRefreshRequest.Source, WeatherRefreshRequest.Title,
            Kind: WeatherJobKinds.RefreshWeather))!;
        return registration.RunAsync(scope.GetRequiredService<IJobHandlerResolver>(), payload, context, default);
    }

    private static ServiceProvider Build(FakeProviders providers, FakePlaces places, Publisher? changes = null, FixedClock? clock = null,
        WeatherTestUser? owner = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        WeatherTestUser.Register(builder.TayOs, places, owner ?? new WeatherTestUser());
        builder.TayOs.AddWeather().AddFeatureProvider<IWeatherPlaceFeatureContext, FakeProviders.Link>();
        builder.Services.AddLogging().AddSingleton(providers).AddSingleton<TimeProvider>(clock ?? new FixedClock())
            .AddSingleton<IOwnerChangePublisher>(changes ?? new Publisher());
        return builder.Services.BuildServiceProvider();
    }

    private static async Task<ITayOsUser> OpenAsync(IServiceProvider root) => await WeatherTestUser.OpenAsync(root);

    private sealed class FixedClock : TimeProvider
    {
        public DateTimeOffset At { get; set; } = Now;

        public override DateTimeOffset GetUtcNow() => At;
    }

    private sealed class Publisher : IOwnerChangePublisher
    {
        public List<(Guid, ChangeTopic)> Published { get; } = [];
        public void Publish(Guid ownerId, ChangeTopic topic) => Published.Add((ownerId, topic));
    }

    private sealed class TestJobContext(ITayOsUser user)
        : JobContext(new(Guid.NewGuid(), Guid.NewGuid(), WeatherJobKinds.RefreshWeather, 1, null, new(user.Id, Guid.NewGuid(), null)),
            user, JobConnection.None, 0, 0, null)
    {
        public List<string> Messages { get; } = [];
        public override JobResult? PartialResult => null;

        protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken)
        {
            Messages.Add(message);
            return Task.FromResult(true);
        }
    }

    /// <summary>Forecasts everywhere and alerts only in the United States, without network calls.</summary>
    private sealed class FakeProviders
    {
        public bool Fail { get; set; }
        public bool FailAlerts { get; set; }
        public bool FailForecast { get; set; }
        public bool DisableNoaa { get; set; }
        public bool DisableForecast { get; set; }
        public Func<long, Task>? BeforeForecast { get; init; }
        public List<long> Reads { get; } = [];

        internal sealed class Link(FakeProviders providers) : IFeatureProvider<IWeatherPlaceFeatureContext>
        {
            public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
            {
                var id = context.Host.Id;
                context.Host.Features.Set<IForecastFeature>(new Forecast(providers, id));
                if (context.Host.Longitude < -60)
                {
                    context.Host.Features.Set<IAlertFeature>(new Alerts(providers, id));
                    context.Host.Features.Set<IRadarFeature>(new Radar(providers, id));
                }
                return next();
            }
        }

        private sealed class Forecast(FakeProviders providers, long id) : IForecastFeature
        {
            public WeatherCredit Credit { get; } = new("Test", "https://example.com/", "CC0", "https://example.com/licence");

            public async Task<WeatherReport> ReadWeatherAsync(CancellationToken ct)
            {
                providers.Reads.Add(id);
                if (providers.BeforeForecast is { } beforeForecast)
                    await beforeForecast(id);
                if (providers.DisableForecast) throw new ProviderDisabledException("Forecasts");
                if (providers.Fail || providers.FailForecast) throw new WeatherUnavailableException();
                return new WeatherReport(Now, null, null);
            }
        }

        private sealed class Alerts(FakeProviders providers, long id) : IAlertFeature
        {
            public Task<AlertReport> ReadAlertsAsync(CancellationToken ct)
            {
                providers.Reads.Add(id);
                if (providers.DisableNoaa) return Task.FromException<AlertReport>(new ProviderDisabledException("NOAA"));
                return providers.Fail || providers.FailAlerts ? Task.FromException<AlertReport>(new AlertsUnavailableException())
                    : Task.FromResult(new AlertReport(Now, AlertCoverage.Covered, []));
            }
        }

        private sealed class Radar(FakeProviders providers, long id) : IRadarFeature
        {
            public Task<RadarReport> ReadRadarAsync(CancellationToken ct)
            {
                providers.Reads.Add(id);
                if (providers.DisableNoaa) return Task.FromException<RadarReport>(new ProviderDisabledException("NOAA"));
                return providers.Fail ? Task.FromException<RadarReport>(new RadarUnavailableException())
                    : Task.FromResult(RadarReport.NotCovered(Now));
            }
        }
    }
}
