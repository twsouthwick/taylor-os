using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Weather.Tests;

/// <summary>Builds a scope's user through the registered <see cref="IUserFeatureContext"/> links, with fake saved places and owner changes.</summary>
internal sealed class WeatherTestUser
{
    private CancellationTokenSource _changed = new();

    public static void Register(IServiceCollection services, IWeatherPlaces places, WeatherTestUser owner)
    {
        services.AddSingleton(places);
        services.AddSingleton<IOwnerChanges>(new Changes(owner));
        services.AddScoped<Holder>();
        services.AddScoped<ITayOsUser>(provider => provider.GetRequiredService<Holder>().User
            ?? throw new InvalidOperationException("The user hasn't been built."));
    }

    public static async Task<IServiceProvider> OpenAsync(IServiceProvider root)
    {
        var scope = root.CreateScope().ServiceProvider;
        var user = new User(Guid.NewGuid(), new FeatureCollection(), NullChangeToken.Singleton);
        await scope.GetRequiredService<IFeatureChain<IUserFeatureContext>>().AddFeaturesAsync(new Context(user, scope), default);
        scope.GetRequiredService<Holder>().User = user;
        return scope;
    }

    /// <summary>Fires the owner's weather place change tokens.</summary>
    public void PlacesChanged() => Interlocked.Exchange(ref _changed, new()).Cancel();

    private sealed class Changes(WeatherTestUser owner) : IOwnerChanges
    {
        public IChangeToken Watch(ChangeTopic topic) => new CancellationChangeToken(owner._changed.Token);
    }

    private sealed class Holder
    {
        public ITayOsUser? User { get; set; }
    }

    private sealed record User(Guid Id, IFeatureCollection Features, IChangeToken ChangeToken) : ITayOsUser;

    private sealed record Context(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
    {
        public void Watch(ChangeTopic topic) { }
    }
}

/// <summary>Saved places held in memory; only listing and the unit are supported.</summary>
internal sealed class FakePlaces(IReadOnlyList<SavedWeatherPlace> places, TemperatureUnit unit = TemperatureUnit.Celsius) : IWeatherPlaces
{
    public IReadOnlyList<SavedWeatherPlace> Places { get; set; } = places;
    public int Reads { get; private set; }

    public Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Places);
    }

    public Task<TemperatureUnit> ReadUnitAsync(CancellationToken ct) => Task.FromResult(unit);
    public Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> RenameAsync(long id, string label, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> SetDefaultAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> SetUnitAsync(TemperatureUnit unit, CancellationToken ct) => throw new NotSupportedException();
}
