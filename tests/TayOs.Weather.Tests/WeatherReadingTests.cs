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
    public async Task ReadsOnASavedPlaceBecomeItsLatestReadingsAndAFailureKeepsTheLastReport()
    {
        var providers = new FakeProviders();
        var root = Build(providers, new FakePlaces([new(Oregon, null, true)]));
        var place = Assert.Single(await (await OpenAsync(root)).WeatherPlaces.ListAsync(default));
        var latest = place.Features.GetRequiredFeature<ILatestWeatherFeature>();
        Assert.Equal(LatestWeather.None, latest.Read());

        var report = await place.Features.GetRequiredFeature<IForecastFeature>().ReadWeatherAsync(default);
        var alerts = await place.Features.GetRequiredFeature<IAlertFeature>().ReadAlertsAsync(default);
        Assert.Same(report, latest.Read().Weather);
        Assert.Same(alerts, latest.Read().Alerts);
        Assert.Null(latest.Read().Radar);

        providers.Fail = true;
        await Assert.ThrowsAsync<WeatherUnavailableException>(() => place.Features.GetRequiredFeature<IForecastFeature>().ReadWeatherAsync(default));
        Assert.Equal((report, true), (latest.Read().Weather, latest.Read().WeatherFailed));
        Assert.False(latest.Read().AlertsFailed);

        // Another owner's place with the same ID has its own readings.
        var other = Assert.Single(await (await OpenAsync(root)).WeatherPlaces.ListAsync(default));
        Assert.Equal(LatestWeather.None, other.Features.GetRequiredFeature<ILatestWeatherFeature>().Read());
    }

    [Fact]
    public async Task AnHourOldRadarReadingIsNoLongerServed()
    {
        var clock = new FixedClock();
        var root = Build(new FakeProviders(), new FakePlaces([new(Oregon, null, true)]), clock: clock);
        var place = Assert.Single(await (await OpenAsync(root)).WeatherPlaces.ListAsync(default));
        var latest = place.Features.GetRequiredFeature<ILatestWeatherFeature>();
        await place.Features.GetRequiredFeature<IRadarFeature>().ReadRadarAsync(default);
        await place.Features.GetRequiredFeature<IForecastFeature>().ReadWeatherAsync(default);

        clock.At = Now.AddMinutes(59);
        Assert.NotNull(latest.Read().Radar);
        clock.At = Now.AddMinutes(61);
        Assert.Null(latest.Read().Radar);
        Assert.NotNull(latest.Read().Weather);
    }

    [Fact]
    public async Task ARefreshReadsEveryPlaceAndTellsTheOwnerAsEachFinishes()
    {
        var providers = new FakeProviders();
        var changes = new Publisher();
        var root = Build(providers, new FakePlaces([new(Oregon, null, true), new(Leeds, null, false)]), changes);
        await using var user = await WeatherTestUser.OpenAsync(root);
        var context = new TestJobContext(user);

        var outcome = await RunAsync(user, context);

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

        places.Places = [.. places.Places, new(Leeds, null, false)];
        owner.PlacesChanged();
        release.SetResult();

        Assert.Equal("Refreshed weather for 2 places.", (await refresh).Message);
        Assert.Equal([Oregon.Id, Oregon.Id, Oregon.Id, Leeds.Id], providers.Reads.Order());
        var newPlace = await user.WeatherPlaces.GetAsync(Leeds.Id, default);
        Assert.NotNull(newPlace?.Features.GetRequiredFeature<ILatestWeatherFeature>().Read().Weather);
    }

    [Fact]
    public async Task ARefreshReportsPartialFailuresAndRetriesWhenEveryReadFails()
    {
        var providers = new FakeProviders { FailAlerts = true };
        var root = Build(providers, new FakePlaces([new(Oregon, null, true)]));
        await using var user = await WeatherTestUser.OpenAsync(root);

        var outcome = await RunAsync(user, new TestJobContext(user));
        Assert.Equal("Refreshed weather for 1 place; 1 reading couldn't be updated.", outcome.Message);

        providers.Fail = true;
        await Assert.ThrowsAsync<TransientJobException>(() => RunAsync(user, new TestJobContext(user)));
    }

    [Fact]
    public async Task ARefreshSkipsUnconfiguredCompanionReadingsWithoutFailing()
    {
        var providers = new FakeProviders { DisableNoaa = true };
        var root = Build(providers, new FakePlaces([new(Oregon, null, true)]));
        await using var user = await WeatherTestUser.OpenAsync(root);

        var outcome = await RunAsync(user, new TestJobContext(user));

        Assert.Equal((1, 0), (outcome.Result.SuccessfulSteps, outcome.Result.FailedSteps));
        Assert.Equal("Refreshed weather for 1 place. NOAA is not configured in Weather places, so its readings were skipped.",
            outcome.Message);
        var latest = Assert.Single(await user.WeatherPlaces.ListAsync(default)).Features.GetRequiredFeature<ILatestWeatherFeature>().Read();
        Assert.NotNull(latest.Weather);
        Assert.Equal((false, "NOAA"), (latest.AlertsFailed, latest.AlertsDisabled));
        Assert.Equal((false, "NOAA"), (latest.RadarFailed, latest.RadarDisabled));

        // Turning the provider back on replaces the disabled state with the new readings.
        providers.DisableNoaa = false;
        await RunAsync(user, new TestJobContext(user));
        latest = Assert.Single(await user.WeatherPlaces.ListAsync(default)).Features.GetRequiredFeature<ILatestWeatherFeature>().Read();
        Assert.Equal((true, (string?)null), (latest.Alerts is not null, latest.AlertsDisabled));

        // Turning it off again drops the earlier alerts so they can't mask the choice.
        providers.DisableNoaa = true;
        await RunAsync(user, new TestJobContext(user));
        latest = Assert.Single(await user.WeatherPlaces.ListAsync(default)).Features.GetRequiredFeature<ILatestWeatherFeature>().Read();
        Assert.Equal((null, "NOAA"), (latest.Alerts, latest.AlertsDisabled));

        // A failing enabled provider is still a failure alongside the skipped one.
        providers.FailForecast = true;
        await Assert.ThrowsAsync<TransientJobException>(() => RunAsync(user, new TestJobContext(user)));

        // With every provider off, nothing was refreshed.
        providers.FailForecast = false;
        providers.DisableForecast = true;
        await Assert.ThrowsAsync<ProviderDisabledException>(() => RunAsync(user, new TestJobContext(user)));
    }

    [Fact]
    public async Task ARefreshWithNoSavedPlacesSucceedsWithoutReading()
    {
        var providers = new FakeProviders();
        await using var user = await WeatherTestUser.OpenAsync(Build(providers, new FakePlaces([])));

        var outcome = await RunAsync(user, new TestJobContext(user));

        Assert.Equal("No saved places to refresh.", outcome.Message);
        Assert.Empty(providers.Reads);
    }

    [Fact]
    public async Task APreviouslyBoundPlaceCannotReadAfterItsSavedConfigurationIsRemoved()
    {
        var providers = new FakeProviders();
        var places = new FakePlaces([new(Oregon, null, true)]);
        await using var root = Build(providers, places);
        await using var user = await WeatherTestUser.OpenAsync(root);
        var place = Assert.Single(await user.WeatherPlaces.ListAsync(default));
        var features = place.Features;
        places.Places = [];

        await Assert.ThrowsAsync<WeatherUnavailableException>(() => features.GetRequiredFeature<IForecastFeature>().ReadWeatherAsync(default));
        await Assert.ThrowsAsync<AlertsUnavailableException>(() => features.GetRequiredFeature<IAlertFeature>().ReadAlertsAsync(default));
        await Assert.ThrowsAsync<RadarUnavailableException>(() => features.GetRequiredFeature<IRadarFeature>().ReadRadarAsync(default));
        Assert.Empty(providers.Reads);
    }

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
