using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Weather;

/// <summary>
/// Each owner's latest readings per saved place, kept in memory for this app instance. Entries for places nobody has read
/// for a day are dropped once the store grows.
/// </summary>
internal sealed class WeatherReadingStore(TimeProvider clock)
{
    private const int PruneAbove = 2000;
    private static readonly TimeSpan Retain = TimeSpan.FromDays(1);
    private readonly ConcurrentDictionary<(Guid Owner, long Place), Entry> _entries = new();

    // Radar image URLs only last as long as the provider caches the frames, so an old radar reading isn't served; the
    // reader then reads radar live.
    private static readonly TimeSpan RadarRetain = TimeSpan.FromHours(1);

    public LatestWeather Read(Guid owner, long place)
    {
        if (!_entries.TryGetValue((owner, place), out var entry)) return LatestWeather.None;
        return entry.Latest.Radar is { } radar && clock.GetUtcNow() - radar.RetrievedAt > RadarRetain
            ? entry.Latest with { Radar = null, RadarFailed = false }
            : entry.Latest;
    }

    public void Update(Guid owner, long place, Func<LatestWeather, LatestWeather> change)
    {
        var now = clock.GetUtcNow();
        _entries.AddOrUpdate((owner, place), (_, state) => new(state.change(LatestWeather.None), state.now),
            (_, entry, state) => new(state.change(entry.Latest), state.now), (change, now));
        if (_entries.Count > PruneAbove)
        {
            foreach (var (key, entry) in _entries)
                if (now - entry.Updated > Retain)
                    _entries.TryRemove(key, out _);
        }
    }

    private sealed record Entry(LatestWeather Latest, DateTimeOffset Updated);
}

/// <summary>
/// Records each forecast, alert and radar read on a saved place, after the provider links have bound them, and adds
/// <see cref="ILatestWeatherFeature"/> so readers can show the latest readings without another provider call.
/// </summary>
internal sealed class LatestWeatherLink(WeatherReadingStore store) : IFeatureProvider<IWeatherPlaceFeatureContext>
{
    internal const int Order = 100;

    public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var features = context.Host.Features;
        var reading = new Reading(store, context.OwnerId, context.Host.Id, features.Get<SavedPlaceReadFence>());
        if (features.Get<IForecastFeature>() is { } forecast)
            features.Set<IForecastFeature>(new Forecast(forecast, reading));
        if (features.Get<IAlertFeature>() is { } alerts)
            features.Set<IAlertFeature>(new Alerts(alerts, reading));
        if (features.Get<IRadarFeature>() is { } radar)
            features.Set<IRadarFeature>(new Radar(radar, reading));
        features.Set<ILatestWeatherFeature>(reading);
        return next();
    }

    private sealed class Reading(WeatherReadingStore store, Guid owner, long place, SavedPlaceReadFence? fence) : ILatestWeatherFeature
    {
        public LatestWeather Read() => store.Read(owner, place);

        public async Task<T> ReadCurrentAsync<T>(Func<CancellationToken, Task<T>> read, Func<Exception> unavailable,
            CancellationToken ct, bool forecast = false)
        {
            if (fence is not null && !await fence.CanReadAsync(forecast, ct))
                throw unavailable();
            return await read(ct);
        }

        public async Task<T> RecordAsync<T, TFailure>(Func<Task<T>> read, Func<LatestWeather, T, LatestWeather> succeeded,
            Func<LatestWeather, LatestWeather> failed, Func<LatestWeather, string, LatestWeather>? disabled = null)
            where TFailure : Exception
        {
            T report;
            try
            {
                report = await read();
            }
            catch (TFailure)
            {
                store.Update(owner, place, failed);
                throw;
            }
            catch (ProviderDisabledException ex) when (disabled is not null)
            {
                store.Update(owner, place, latest => disabled(latest, ex.ProviderName));
                throw;
            }
            store.Update(owner, place, latest => succeeded(latest, report));
            return report;
        }
    }

    private sealed class Forecast(IForecastFeature inner, Reading reading) : IForecastFeature
    {
        public WeatherCredit Credit => inner.Credit;

        public Task<WeatherReport> ReadWeatherAsync(CancellationToken ct) =>
            reading.RecordAsync<WeatherReport, WeatherUnavailableException>(
                () => reading.ReadCurrentAsync(inner.ReadWeatherAsync, static () => new WeatherUnavailableException(), ct, forecast: true),
                (latest, report) => latest with { Weather = report, WeatherFailed = false },
                latest => latest with { WeatherFailed = true });
    }

    private sealed class Alerts(IAlertFeature inner, Reading reading) : IAlertFeature
    {
        public Task<AlertReport> ReadAlertsAsync(CancellationToken ct) =>
            reading.RecordAsync<AlertReport, AlertsUnavailableException>(
                () => reading.ReadCurrentAsync(inner.ReadAlertsAsync, static () => new AlertsUnavailableException(), ct),
                (latest, report) => latest with { Alerts = report, AlertsFailed = false, AlertsDisabled = null },
                latest => latest with { AlertsFailed = true },
                (latest, provider) => latest with { Alerts = null, AlertsFailed = false, AlertsDisabled = provider });
    }

    private sealed class Radar(IRadarFeature inner, Reading reading) : IRadarFeature
    {
        public Task<RadarReport> ReadRadarAsync(CancellationToken ct) =>
            reading.RecordAsync<RadarReport, RadarUnavailableException>(
                () => reading.ReadCurrentAsync(inner.ReadRadarAsync, static () => new RadarUnavailableException(), ct),
                (latest, report) => latest with { Radar = report, RadarFailed = false, RadarDisabled = null },
                latest => latest with { RadarFailed = true },
                (latest, provider) => latest with { Radar = null, RadarFailed = false, RadarDisabled = provider });
    }
}

/// <summary>The saved payload of a <see cref="WeatherJobKinds.RefreshWeather"/> job. The handler reads the places when it runs.</summary>
internal sealed record WeatherRefreshPayload;

/// <summary>
/// Reads the forecast, alerts and radar for each of the owner's saved places in turn, so their latest readings update,
/// and tells the owner's panes after each place.
/// </summary>
internal sealed class WeatherRefreshJobHandler(IOwnerChangePublisher changes) : IJobHandler<WeatherRefreshPayload>
{
    public async Task<JobOutcome> RunAsync(WeatherRefreshPayload payload, JobContext context, CancellationToken ct)
    {
        var places = (await context.User.WeatherPlaces.ListAsync(ct)).ToList();
        if (places.Count == 0)
            return new(new([], [], 0, 0), "No saved places to refresh.");

        var result = new JobResult([], [], 0, 0);
        ProviderDisabledException? disabled = null;
        var reconciled = false;
        for (var index = 0; index < places.Count; index++)
        {
            var place = places[index];
            var features = place.Features;
            var reads = await Task.WhenAll(
                ReadAsync<WeatherUnavailableException>(features.Get<IForecastFeature>()?.ReadWeatherAsync(ct)),
                ReadAsync<AlertsUnavailableException>(features.Get<IAlertFeature>()?.ReadAlertsAsync(ct)),
                ReadAsync<RadarUnavailableException>(features.Get<IRadarFeature>()?.ReadRadarAsync(ct)));
            disabled ??= reads.Select(read => read.Disabled).FirstOrDefault(failure => failure is not null);
            var failed = reads.Count(read => read.Succeeded == false);
            result = result with
            {
                SuccessfulSteps = result.SuccessfulSteps + reads.Count(read => read.Succeeded == true),
                FailedSteps = result.FailedSteps + failed,
            };
            if (failed > 0)
                context.Log.LogWarning("{Failed} weather reading(s) failed for place {Index} of {Count}.", failed, index + 1, places.Count);
            changes.Publish(context.User.Id, WeatherChangeTopics.Readings);
            if (index == places.Count - 1 && !reconciled)
            {
                // Saves made while the job was running coalesce into it. Reconcile once after the initial pass
                // without rereading the same places or keeping a busy owner's refresh running indefinitely.
                reconciled = true;
                var seen = places.Select(saved => saved.Id).ToHashSet();
                var current = await context.User.WeatherPlaces.ListAsync(ct);
                places.AddRange(current.Where(saved => seen.Add(saved.Id)));
            }
            if (index < places.Count - 1)
                await context.ReportAsync(context.Checkpoint + 1, Math.Max(context.Progress, (index + 1) * 99 / places.Count),
                    $"Refreshed {index + 1} of {places.Count} places.", result, ct);
        }

        if (result.SuccessfulSteps == 0 && result.FailedSteps == 0 && disabled is not null)
            throw disabled;

        if (result.SuccessfulSteps == 0 && result.FailedSteps > 0)
            throw new TransientJobException("Weather providers are temporarily unavailable. Try again shortly.");

        if (result.SuccessfulSteps == 0)
            return new(result, "No active weather readings to refresh.");

        var count = places.Count == 1 ? "1 place" : $"{places.Count} places";
        var message = result.FailedSteps == 0
            ? $"Refreshed weather for {count}."
            : $"Refreshed weather for {count}; {result.FailedSteps} {(result.FailedSteps == 1 ? "reading" : "readings")} couldn't be updated.";
        return new(result, disabled is null ? message
            : $"{message} {disabled.ProviderName} is not configured in Weather places, so its readings were skipped.");
    }

    /// <summary>
    /// True when the read succeeded, false when its provider was unavailable, and null when the place has no such feature or
    /// its provider is turned off. A turned-off provider is the owner's choice, not a failed reading.
    /// </summary>
    private static async Task<(bool? Succeeded, ProviderDisabledException? Disabled)> ReadAsync<TFailure>(Task? read)
        where TFailure : Exception
    {
        if (read is null)
            return (null, null);
        try
        {
            await read;
            return (true, null);
        }
        catch (ProviderDisabledException ex)
        {
            return (null, ex);
        }
        catch (TFailure)
        {
            return (false, null);
        }
    }
}

internal static class WeatherReadingRegistration
{
    // One refresh at a time per owner, in Weather's own lane.
    private const string WeatherLane = ":weather";

    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddWeatherReadings()
        {
            var services = builder.Builder.Services;
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<WeatherReadingStore>();
            return builder.AddFeatureProvider<IWeatherPlaceFeatureContext, LatestWeatherLink>(LatestWeatherLink.Order)
                .AddJob<WeatherRefreshPayload, WeatherRefreshJobHandler>(WeatherJobKinds.RefreshWeather, replaySafe: true,
                    lane: WeatherLane, coalescing: JobCoalescing.SameKind, connection: JobConnection.None,
                    createPayload: _ => new WeatherRefreshPayload(),
                    labels: new(WeatherRefreshRequest.Source, WeatherRefreshRequest.Title),
                    recordCopilotSessions: false,
                    connectionNotUsedMessage: "Weather refresh does not use a connected account.");
        }
    }
}
