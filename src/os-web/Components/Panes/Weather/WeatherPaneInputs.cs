using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;
using Module = TayOs.Weather;

namespace TayOs.Components.Panes.Weather;

/// <summary>Adapts the weather module's places and providers to the pane's own contracts.</summary>
internal sealed class WeatherPaneSource(Module.IWeatherPlaces places, Module.IWeatherProvider weather,
    Module.IRadarProvider radar, Module.IAlertProvider alerts, ICurrentUser user,
    IOwnerChangePublisher changes) : IWeatherPaneInputs
{
    public async Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct) =>
        (await places.ListAsync(ct)).Select(place => new SavedWeatherPlace(ToPane(place.Location), place.Label, place.IsDefault))
            .ToList();

    public async Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct)
    {
        _ = user.User;
        try
        {
            return [.. (await weather.SearchAsync(query, ct)).Select(ToPane)];
        }
        catch (Module.WeatherUnavailableException)
        {
            throw new WeatherUnavailableException();
        }
    }

    public async Task<WeatherReport> ReadWeatherAsync(WeatherLocation location, CancellationToken ct)
    {
        _ = user.User;
        Module.WeatherReport report;
        try
        {
            report = await weather.ReadWeatherAsync(location.Latitude, location.Longitude, ct);
        }
        catch (Module.WeatherUnavailableException)
        {
            throw new WeatherUnavailableException();
        }

        return new(report.RetrievedAt,
            report.Current is { } current
                ? new(current.ModelTime, current.Temperature, current.FeelsLike, current.WindSpeed, current.Humidity, current.Precipitation)
                : null,
            report.Forecast is { } forecast
                ? new(forecast.TimeZone,
                    [.. forecast.Hours.Select(hour => new HourlyForecast(hour.Time, hour.Temperature, hour.PrecipitationChance,
                        hour.WindSpeed, hour.WindGusts))],
                    [.. forecast.Days.Select(day => new DailyForecast(day.Date, day.High, day.Low, day.PrecipitationChance,
                        day.WindSpeed, day.WindGusts, day.Sunrise, day.Sunset))])
                : null);
    }

    public async Task<RadarReport> ReadRadarAsync(WeatherLocation location, CancellationToken ct)
    {
        _ = user.User;
        Module.RadarReport report;
        try
        {
            report = await radar.ReadRadarAsync(location.Latitude, location.Longitude, ct);
        }
        catch (Module.RadarUnavailableException)
        {
            throw new RadarUnavailableException();
        }

        return new(report.RetrievedAt, (RadarCoverage)report.Coverage,
            [.. report.Frames.Select(frame => new RadarFrame(frame.CapturedAt, (RadarFrameState)frame.State, frame.Image))],
            report.BaseMap);
    }

    public async Task<AlertReport> ReadAlertsAsync(WeatherLocation location, CancellationToken ct)
    {
        _ = user.User;
        Module.AlertReport report;
        try
        {
            report = await alerts.ReadAlertsAsync(location.Latitude, location.Longitude, ct);
        }
        catch (Module.AlertsUnavailableException)
        {
            throw new AlertsUnavailableException();
        }

        return new(report.RetrievedAt, (AlertCoverage)report.Coverage,
            [.. report.Alerts.Select(alert => new WeatherAlert(alert.Id, alert.Event, (AlertSeverity)alert.Severity, alert.Headline,
                alert.Area, alert.Effective, alert.Expires, alert.Ends, alert.Issuer, alert.IssuerLink, alert.Description,
                alert.Instruction))]);
    }

    public async Task<TemperatureUnit> ReadUnitAsync(CancellationToken ct) => (TemperatureUnit)await places.ReadUnitAsync(ct);

    public async Task SetUnitAsync(TemperatureUnit unit, CancellationToken ct)
    {
        var owner = user.User.Id;
        if (await places.SetUnitAsync((Module.TemperatureUnit)unit, ct))
            changes.Publish(owner, WeatherPaneView.PreferencesChanged);
    }

    public async Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct)
    {
        var owner = user.User.Id;
        var result = (SaveWeatherPlaceResult)await places.SaveAsync(ToModule(location), ct);
        if (result == SaveWeatherPlaceResult.Saved)
            changes.Publish(owner, WeatherPaneView.SavedPlacesChanged);
        return result;
    }

    public Task<bool> RenameAsync(long id, string label, CancellationToken ct) =>
        NotifyAsync(() => places.RenameAsync(id, label, ct));

    public Task<bool> RemoveAsync(long id, CancellationToken ct) => NotifyAsync(() => places.RemoveAsync(id, ct));

    public Task<bool> SetDefaultAsync(long id, CancellationToken ct) => NotifyAsync(() => places.SetDefaultAsync(id, ct));

    private async Task<bool> NotifyAsync(Func<Task<bool>> update)
    {
        var owner = user.User.Id;
        if (!await update()) return false;
        changes.Publish(owner, WeatherPaneView.SavedPlacesChanged);
        return true;
    }

    private static WeatherLocation ToPane(Module.WeatherLocation location) =>
        new(location.Id, location.City, location.Region, location.Country, location.Latitude, location.Longitude);

    private static Module.WeatherLocation ToModule(WeatherLocation location) =>
        new(location.Id, location.City, location.Region, location.Country, location.Latitude, location.Longitude);
}

internal static class WeatherPaneInputs
{
    internal static IServiceCollection AddWeatherPaneInputs(this IServiceCollection services)
    {
        var options = services.LastOrDefault(service => !service.IsKeyedService && service.ServiceType == typeof(Module.WeatherOptions));
        if (options?.ImplementationInstance is not Module.WeatherOptions { Enabled: true })
            return services;
        services.TryAddScoped<IWeatherPaneInputs, WeatherPaneSource>();
        return services.AddPaneView<WeatherPaneView>();
    }
}
