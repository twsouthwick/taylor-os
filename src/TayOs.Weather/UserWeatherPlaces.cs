using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Weather;

internal sealed class WeatherTodaySource : ITodaySourceRequirement
{
    public async Task<bool> HasSourceAsync(ITayOsUser user, CancellationToken ct) =>
        (await user.WeatherPlaces.ListAsync(ct)).Count > 0;
}

/// <summary>
/// Weather's owner link. Adds the user's place and unit store, daily forecast and saved place hosts, which load on first
/// read rather than when the user opens.
/// </summary>
internal sealed class WeatherPlaceUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        context.Watch(WeatherPlaceStore.PlacesChanged);
        user.Features.Set<IWeatherPlaces>(ActivatorUtilities.CreateInstance<WeatherPlaceStore>(context.Services, user));
        user.Features.Set<IDailyWeather>(new DailyWeatherReader(user));
        user.Features.Set<IUserWeatherPlaces>(new UserWeatherPlaces(user, context.Services));
        user.SetAgentToolScope<WeatherForecastSource>(() => new WeatherForecastScope(user));
        user.SetAgentToolScope<WeatherAlertSource>(() => new WeatherAlertScope(user));
        return next();
    }
}

/// <summary>
/// Builds each saved place through the <see cref="IWeatherPlaceFeatureContext"/> chain and keys it on the user by its ID.
/// Places load on first read, so scopes that never read weather, and hosts without the weather store, never query it.
/// A read after the owner's places change rebuilds them all. Each place's features come from the scope's
/// <see cref="FeatureHostLifetime"/>, so its registered resources are released when it is replaced or the user is disposed.
/// </summary>
internal sealed class UserWeatherPlaces(ITayOsUser user, IServiceProvider services) : IUserWeatherPlaces
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChangeToken? _changed;
    private IReadOnlyList<string> _keys = [];

    public async Task<IReadOnlyList<IWeatherPlace>> ListAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        return user.Features.GetAll<IWeatherPlace>();
    }

    public async Task<IWeatherPlace?> GetAsync(long id, CancellationToken ct)
    {
        await LoadAsync(ct);
        return user.Features.GetKeyed<IWeatherPlace>(Key(id));
    }

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);

    private async Task LoadAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _changed) is { HasChanged: false })
            return;

        await _gate.WaitAsync(ct);
        try
        {
            if (_changed is { HasChanged: false })
                return;

            // Watch before reading, so a change that commits while the places load still rebuilds them on the next read.
            var changed = new CompositeChangeToken(
                [user.Changes.Watch(WeatherPlaceStore.PlacesChanged), user.Changes.Watch(IUserProviders.Changed)]);
            var store = user.SavedWeatherPlaces;
            var saved = await store.ListAsync(ct);
            var companionsConfigured = saved.Any(place => place.ResumeRequired)
                && (await user.Providers.ListAsync(ct)).Any(choice => choice is { Enabled: true, Provider.RequiresSetup: true }
                    && choice.Provider.Capabilities.Any(type => type == typeof(IRadarFeature) || type == typeof(IAlertFeature)));
            var chain = services.GetService<IFeatureChain<IWeatherPlaceFeatureContext>>();
            var places = new List<IWeatherPlace>(saved.Count);
            var lifetime = services.GetRequiredService<FeatureHostLifetime>();
            try
            {
                foreach (var place in saved)
                {
                    var host = new WeatherPlace(place.Location.Id, place.Label ?? place.Location.City, place.Location.Latitude,
                        place.Location.Longitude, lifetime.CreateFeatures(), changed);
                    if (chain is not null && (!place.ResumeRequired || companionsConfigured))
                    {
                        host.Features.Set(new SavedPlaceReadFence(store, host.Id));
                        await chain.AddFeaturesAsync(new Context(host, services, user), ct);
                        if (place.ResumeRequired)
                            host.Features.Set<IForecastFeature>(null);
                    }
                    places.Add(host);
                }
            }
            catch
            {
                foreach (var place in places)
                    await FeatureHostLifetime.ReleaseAsync(place);
                throw;
            }

            foreach (var key in _keys)
                await user.Features.RemoveKeyedAsync<IWeatherPlace>(key);
            foreach (var place in places)
                user.Features.AddKeyed(Key(place.Id), place);
            _keys = [.. places.Select(place => Key(place.Id))];
            Volatile.Write(ref _changed, changed);
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record WeatherPlace(long Id, string Name, double Latitude, double Longitude, IFeatureCollection Features,
        IChangeToken ChangeToken) : IWeatherPlace;

    private sealed record Context(IWeatherPlace Host, IServiceProvider Services, ITayOsUser User) : IWeatherPlaceFeatureContext;
}

internal sealed record SavedPlaceReadFence(IWeatherPlaces Store, long Id)
{
    public Task<bool> CanReadAsync(bool forecast, CancellationToken ct) => Store.CanReadAsync(Id, forecast, ct);
}
