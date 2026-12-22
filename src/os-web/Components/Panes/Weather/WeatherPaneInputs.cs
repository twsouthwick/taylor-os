using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Components.Panes.Weather;

internal sealed class WeatherPaneInputs(WeatherPlaceStore store, IWeatherProvider weather, IRadarProvider radar,
    IAlertProvider alerts, ICurrentUser user,
    IOwnerChangePublisher changes) : IWeatherPaneInputs
{
    public Task<List<SavedWeatherPlace>> ListAsync(CancellationToken ct) => store.ListAsync(ct);

    public Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct)
    {
        _ = user.User;
        return weather.SearchAsync(query, ct);
    }

    public Task<WeatherReport> ReadWeatherAsync(WeatherLocation location, CancellationToken ct)
    {
        _ = user.User;
        return weather.ReadWeatherAsync(location.Latitude, location.Longitude, ct);
    }

    public Task<RadarReport> ReadRadarAsync(WeatherLocation location, CancellationToken ct)
    {
        _ = user.User;
        return radar.ReadRadarAsync(location.Latitude, location.Longitude, ct);
    }

    public Task<AlertReport> ReadAlertsAsync(WeatherLocation location, CancellationToken ct)
    {
        _ = user.User;
        return alerts.ReadAlertsAsync(location.Latitude, location.Longitude, ct);
    }

    public Task<TemperatureUnit> ReadUnitAsync(CancellationToken ct) => store.ReadUnitAsync(ct);

    public async Task SetUnitAsync(TemperatureUnit unit, CancellationToken ct)
    {
        var owner = user.User.Id;
        if (await store.SetUnitAsync(unit, ct))
            changes.Publish(owner, WeatherPaneView.PreferencesChanged);
    }

    public async Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct)
    {
        var owner = user.User.Id;
        var result = await store.SaveAsync(location, ct);
        if (result == SaveWeatherPlaceResult.Saved)
            changes.Publish(owner, WeatherPaneView.SavedPlacesChanged);
        return result;
    }

    public Task<bool> RenameAsync(long id, string label, CancellationToken ct) =>
        NotifyAsync(() => store.RenameAsync(id, label, ct));

    public Task<bool> RemoveAsync(long id, CancellationToken ct) => NotifyAsync(() => store.RemoveAsync(id, ct));

    public Task<bool> SetDefaultAsync(long id, CancellationToken ct) => NotifyAsync(() => store.SetDefaultAsync(id, ct));

    private async Task<bool> NotifyAsync(Func<Task<bool>> update)
    {
        var owner = user.User.Id;
        if (!await update()) return false;
        changes.Publish(owner, WeatherPaneView.SavedPlacesChanged);
        return true;
    }
}

internal static class WeatherPaneRegistration
{
    extension(IServiceCollection services)
    {
        internal IServiceCollection AddWeatherPaneInputs()
        {
            services.TryAddScoped<IWeatherPaneInputs, WeatherPaneInputs>();
            services.TryAddScoped<WeatherPlaceStore>();
            services.TryAddSingleton<WeatherRequestBudget>();
            services.TryAddSingleton<IWeatherProvider, OpenMeteoProvider>();
            services.TryAddSingleton<IRadarProvider, NoaaRadarProvider>();
            services.TryAddSingleton<IAlertProvider, NwsAlertProvider>();
            AddClient(OpenMeteoProvider.GeocodingClient, "Weather:GeocodingUrl", 128 * 1024);
            AddClient(OpenMeteoProvider.ForecastClient, "Weather:ForecastUrl", 128 * 1024);
            AddClient(NoaaRadarProvider.RadarClient, "Weather:RadarUrl", 2 * 1024 * 1024);
            AddClient(NwsAlertProvider.AlertsClient, "Weather:AlertsUrl", 1024 * 1024);
            // The NWS API requires a User-Agent that identifies the application. It names the deployment, never the user.
            services.AddHttpClient(NwsAlertProvider.AlertsClient, (provider, client) =>
            {
                var agent = provider.GetRequiredService<IConfiguration>()["Weather:AlertsUserAgent"];
                if (string.IsNullOrWhiteSpace(agent) || !client.DefaultRequestHeaders.UserAgent.TryParseAdd(agent))
                    client.DefaultRequestHeaders.UserAgent.ParseAdd(NwsAlertProvider.DefaultUserAgent);
                client.DefaultRequestHeaders.Accept.ParseAdd("application/geo+json");
            });
            return services;

            void AddClient(string name, string setting, int maxResponseSize)
            {
                services.AddHttpClient(name, (provider, client) =>
                    {
                        var value = provider.GetRequiredService<IConfiguration>()[setting];
                        if (!Uri.TryCreate(value, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
                            throw new InvalidOperationException($"{setting} must be an absolute HTTPS URL.");
                        client.BaseAddress = address;
                        client.Timeout = TimeSpan.FromSeconds(10);
                        client.MaxResponseContentBufferSize = maxResponseSize;
                    })
                    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                    {
                        UseCookies = false,
                        AllowAutoRedirect = false,
                        ActivityHeadersPropagator = null,
                    })
                    .RemoveAllLoggers();
            }
        }
    }
}
