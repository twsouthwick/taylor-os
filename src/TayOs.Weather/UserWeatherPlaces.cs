using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Weather;

/// <summary>Adds the user's saved weather places, which load on first read rather than when the user's scope opens.</summary>
internal sealed class WeatherPlaceUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Watch(WeatherPlaceStore.PlacesChanged);
        context.Host.Features.Set<IUserWeatherPlaces>(new UserWeatherPlaces(context.Host, context.Services));
        return next();
    }
}

/// <summary>
/// Builds each saved place through the <see cref="IWeatherPlaceFeatureContext"/> chain and keys it on the user by its ID.
/// Places load on first read, so scopes that never read weather, and hosts without the weather store, never query it.
/// A read after the owner's places change rebuilds them all.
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
            var changed = services.GetRequiredService<IOwnerChanges>().Watch(WeatherPlaceStore.PlacesChanged);
            var saved = await services.GetRequiredService<IWeatherPlaces>().ListAsync(ct);
            var chain = services.GetService<IFeatureChain<IWeatherPlaceFeatureContext>>();
            var places = new List<IWeatherPlace>(saved.Count);
            var lifetime = services.GetRequiredService<FeatureHostLifetime>();
            try
            {
                foreach (var place in saved)
                {
                    var host = new WeatherPlace(place.Location.Id, place.Label ?? place.Location.City, place.Location.Latitude,
                        place.Location.Longitude, lifetime.CreateFeatures(), changed);
                    if (chain is not null)
                        await chain.AddFeaturesAsync(new Context(host, services), ct);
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

    private sealed record Context(IWeatherPlace Host, IServiceProvider Services) : IWeatherPlaceFeatureContext;
}
