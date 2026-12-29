using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;
using TayOs.Weather;
using Module = TayOs.Weather;

namespace TayOs.Components.Panes.Weather;

/// <summary>
/// Adapts the weather module's places, place search and the features on the user's saved places to the pane's own
/// contracts. A place without radar or alerts reads as not covered. When the saved places can't be loaded, each read is
/// unavailable, like a provider failure. A radar or alert read whose provider is turned off throws
/// <see cref="ProviderDisabledException"/>, so the pane can say so instead of reporting a failure.
/// </summary>
internal sealed class WeatherPaneSource(Module.IWeatherPlaceSearch? search, ITayOsUser owner,
    IOwnerChangePublisher changes, TimeProvider clock, IPaneFailures failures) : IWeatherPaneInputs, IWeatherSettingsInputs
{
    private Module.IWeatherPlaces places => owner.SavedWeatherPlaces;

    internal static void Attach(ITayOsUser user, IServiceProvider services)
    {
        if (services.GetService<Module.WeatherOptions>() is { } options
            && user.Features.Get<Module.IWeatherPlaces>() is not null)
        {
            var source = new WeatherPaneSource(services.GetService<Module.IWeatherPlaceSearch>(), user,
                services.GetRequiredService<IOwnerChangePublisher>(), services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<IPaneFailures>());
            if (options.Enabled)
                user.Features.Set<IWeatherPaneInputs>(source);
            user.Features.Set<IWeatherSettingsInputs>(source);
        }
    }

    Task<IReadOnlyList<SavedWeatherPlace>> IWeatherSettingsInputs.ListAsync(CancellationToken ct) => ListSavedAsync(ct);

    private async Task<IReadOnlyList<SavedWeatherPlace>> ListSavedAsync(CancellationToken ct) =>
        (await places.ListAsync(ct)).Select(place => new SavedWeatherPlace(ToPane(place.Location), place.Label, place.IsDefault)
            { ResumeRequired = place.ResumeRequired })
            .ToList();

    public async Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct)
    {
        var saved = await ListSavedAsync(ct);
        var hosts = await owner.WeatherPlaces.ListAsync(ct);
        var savedIds = saved.Select(place => place.Location.Id).ToHashSet();
        return [.. saved, .. hosts.Where(host => !savedIds.Contains(host.Id)).Select(host =>
            new SavedWeatherPlace(new(host.Id, host.Name, null, null, host.Latitude, host.Longitude), null, false))];
    }

    public async Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct)
    {
        if (search is null)
            throw new WeatherUnavailableException();
        try
        {
            return [.. (await search.SearchAsync(owner, query, ct)).Select(location => ToPane(location))];
        }
        catch (Module.WeatherUnavailableException)
        {
            throw new WeatherUnavailableException();
        }
    }

    public async Task<WeatherReport> ReadWeatherAsync(WeatherLocation location, CancellationToken ct)
    {
        Module.IForecastFeature feature;
        Module.WeatherReport report;
        try
        {
            feature = (await PlaceAsync(location, ct))?.Features.Get<Module.IForecastFeature>()
                ?? throw new Module.WeatherUnavailableException();
            report = await feature.ReadWeatherAsync(ct);
        }
        catch (Exception ex) when (ex is Module.WeatherUnavailableException or SavedPlacesUnavailableException or ProviderDisabledException)
        {
            throw new WeatherUnavailableException();
        }

        return ToPane(report, feature.Credit);
    }

    public async Task<RadarReport> ReadRadarAsync(WeatherLocation location, CancellationToken ct)
    {
        Module.RadarReport report;
        try
        {
            report = (await PlaceAsync(location, ct))?.Features.Get<Module.IRadarFeature>() is { } radar
                ? await radar.ReadRadarAsync(ct)
                : Module.RadarReport.NotCovered(clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is Module.RadarUnavailableException or SavedPlacesUnavailableException)
        {
            throw new RadarUnavailableException();
        }

        return ToPane(report);
    }

    public async Task<AlertReport> ReadAlertsAsync(WeatherLocation location, CancellationToken ct)
    {
        Module.AlertReport report;
        try
        {
            report = (await PlaceAsync(location, ct))?.Features.Get<Module.IAlertFeature>() is { } alerts
                ? await alerts.ReadAlertsAsync(ct)
                : Module.AlertReport.NotCovered(clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is Module.AlertsUnavailableException or SavedPlacesUnavailableException)
        {
            throw new AlertsUnavailableException();
        }

        return ToPane(report);
    }

    public async Task<PlaceReadings> ReadLatestAsync(WeatherLocation location, CancellationToken ct)
    {
        Module.IWeatherPlace? place;
        try
        {
            place = await PlaceAsync(location, ct);
        }
        catch (SavedPlacesUnavailableException)
        {
            return PlaceReadings.None;
        }
        if (place is null)
            return PlaceReadings.None;

        var features = place.Features;
        var latest = features.Get<Module.ILatestWeatherFeature>()?.Read() ?? Module.LatestWeather.None;
        var now = clock.GetUtcNow();
        // An unchanged reading maps to the same pane report, so the pane doesn't treat it as new (and restart radar playback).
        return new(
            latest.Weather is { } weather && features.Get<Module.IForecastFeature>() is { } forecast
                ? _weatherReadings.GetValue(weather, report => ToPane(report, forecast.Credit)) : null,
            latest.WeatherFailed,
            features.Get<Module.IAlertFeature>() is null ? AlertReport.NotCovered(now)
                : latest.Alerts is { } alerts ? _alertReadings.GetValue(alerts, ToPane) : null,
            latest.AlertsFailed,
            features.Get<Module.IRadarFeature>() is null ? RadarReport.NotCovered(now)
                : latest.Radar is { } radar ? _radarReadings.GetValue(radar, ToPane) : null,
            latest.RadarFailed)
        {
            AlertsDisabled = features.Get<Module.IAlertFeature>() is null ? null : latest.AlertsDisabled,
            RadarDisabled = features.Get<Module.IRadarFeature>() is null ? null : latest.RadarDisabled,
        };
    }

    private readonly ConditionalWeakTable<Module.WeatherReport, WeatherReport> _weatherReadings = new();
    private readonly ConditionalWeakTable<Module.AlertReport, AlertReport> _alertReadings = new();
    private readonly ConditionalWeakTable<Module.RadarReport, RadarReport> _radarReadings = new();

    public async Task<TemperatureUnit?> ReadUnitAsync(CancellationToken ct) => (TemperatureUnit?)await places.ReadUnitAsync(ct);

    public async Task SetUnitAsync(TemperatureUnit unit, CancellationToken ct)
    {
        if (await places.SetUnitAsync((Module.TemperatureUnit)unit, ct))
            changes.Publish(owner.Id, WeatherPaneView.PreferencesChanged);
    }

    public async Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct)
    {
        var result = (SaveWeatherPlaceResult)await places.SaveAsync(ToModule(location), ct);
        if (result is SaveWeatherPlaceResult.Saved or SaveWeatherPlaceResult.SavedAsDefault)
            changes.Publish(owner.Id, WeatherPaneView.SavedPlacesChanged);
        return result;
    }

    public Task<bool> RenameAsync(long id, string label, CancellationToken ct) =>
        NotifyAsync(() => places.RenameAsync(id, label, ct));

    public Task<bool> RemoveAsync(long id, CancellationToken ct) => NotifyAsync(() => places.RemoveAsync(id, ct));

    public Task<bool> SetDefaultAsync(long id, CancellationToken ct) => NotifyAsync(() => places.SetDefaultAsync(id, ct));

    public Task<bool> ResumeAsync(long id, CancellationToken ct) => NotifyAsync(() => places.ResumeAsync(id, ct));

    private async Task<bool> NotifyAsync(Func<Task<bool>> update)
    {
        if (!await update()) return false;
        changes.Publish(owner.Id, WeatherPaneView.SavedPlacesChanged);
        return true;
    }

    /// <summary>The saved place's host. Failing to load saved places reads as the provider being unavailable.</summary>
    private async Task<Module.IWeatherPlace?> PlaceAsync(WeatherLocation location, CancellationToken ct)
    {
        try
        {
            return await owner.WeatherPlaces.GetAsync(location.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && (failures.IsTransient(ex) || failures.IsSavedDataUnavailable(ex)))
        {
            throw new SavedPlacesUnavailableException(ex);
        }
    }

    private sealed class SavedPlacesUnavailableException(Exception inner) : Exception("Saved weather places are unavailable.", inner);

    private static WeatherReport ToPane(Module.WeatherReport report, TayOs.Services.Weather.WeatherCredit credit) =>
        new(report.RetrievedAt,
            report.Current is { } current
                ? new(current.ModelTime, current.Temperature, current.FeelsLike, current.WindSpeed, current.Humidity, current.Precipitation)
                {
                    Condition = current.Condition,
                    IsDay = current.IsDay,
                }
                : null,
            report.Forecast is { } forecast
                ? new(forecast.TimeZone,
                    [.. forecast.Hours.Select(hour => new HourlyForecast(hour.Time, hour.Temperature, hour.PrecipitationChance,
                        hour.WindSpeed, hour.WindGusts) { Condition = hour.Condition, IsDay = hour.IsDay })],
                    [.. forecast.Days.Select(day => new DailyForecast(day.Date, day.High, day.Low, day.PrecipitationChance,
                        day.WindSpeed, day.WindGusts, day.Sunrise, day.Sunset) { Condition = day.Condition })])
                : null)
        {
            Credit = new(credit.Source, credit.SourceUrl, credit.Licence, credit.LicenceUrl),
        };

    private static RadarReport ToPane(Module.RadarReport report) =>
        new(report.RetrievedAt, (RadarCoverage)report.Coverage,
            [.. report.Frames.Select(frame => new RadarFrame(frame.CapturedAt, (RadarFrameState)frame.State, frame.Image))],
            report.BaseMap);

    private static AlertReport ToPane(Module.AlertReport report) =>
        new(report.RetrievedAt, (AlertCoverage)report.Coverage,
            [.. report.Alerts.Select(alert => new WeatherAlert(alert.Id, alert.Event, (AlertSeverity)alert.Severity, alert.Headline,
                alert.Area, alert.Effective, alert.Expires, alert.Ends, alert.Issuer, alert.IssuerLink, alert.Description,
                alert.Instruction))]);

    private static WeatherLocation ToPane(Module.WeatherLocation location) =>
        new(location.Id, location.City, location.Region, location.Country, location.Latitude, location.Longitude);

    private static Module.WeatherLocation ToModule(WeatherLocation location) =>
        new(location.Id, location.City, location.Region, location.Country, location.Latitude, location.Longitude);
}

internal static class WeatherPaneInputs
{
    internal static IServiceCollection AddWeatherPaneInputs(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderGroup, WeatherPlacesSection.Group>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionGroup, WeatherConnections>());
        var options = services.LastOrDefault(service => !service.IsKeyedService && service.ServiceType == typeof(Module.WeatherOptions));
        if (options?.ImplementationInstance is not Module.WeatherOptions weather)
            return services;
        services.AddSettingsSection<WeatherPlacesSection>();
        return weather.Enabled ? services.AddPaneView<WeatherPaneView>() : services;
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            WeatherPaneSource.Attach(context.Host, context.Services);
        }
    }
}
