using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Weather.Tests;

/// <summary>
/// Opens users through the registered <see cref="IUserFeatureContext"/> links, seeded with owner changes the test fires,
/// and replaces each user's stored places with fake ones after the Weather owner link adds them.
/// </summary>
internal sealed class WeatherTestUser
{
    private CancellationTokenSource _changed = new();

    public static void Register(ITayOsBuilder tayOs, IWeatherPlaces places, WeatherTestUser owner)
    {
        tayOs.Builder.Services.AddSingleton(new Fakes(places, owner));
        // The job runner checks that a handler's scope belongs to the job's owner.
        tayOs.Builder.Services.AddScoped<Holder>();
        tayOs.Builder.Services.AddScoped<ITayOsUser>(provider => provider.GetRequiredService<Holder>().User
            ?? throw new InvalidOperationException("The user hasn't been opened."));
        tayOs.Builder.Services.TryAddSingleton<IOwnerChangePublisher>(new NoChanges());
        tayOs.AddFeatureProvider<IUserFeatureContext, FakePlacesLink>(order: 10);
    }

    /// <summary>Opens a new owner's user in its own scope. Disposing it releases its feature hosts, then the scope.</summary>
    public static async Task<OpenedUser> OpenAsync(IServiceProvider root)
    {
        var scope = root.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var features = services.GetRequiredService<FeatureHostLifetime>().CreateFeatures();
        features.Set<IUserChanges>(new Changes(services.GetRequiredService<Fakes>().Owner));
        features.Set<IUserProviders>(new WeatherTestServices.WeatherChoices());
        var user = new OpenedUser(Guid.NewGuid(), features, scope);
        services.GetRequiredService<Holder>().User = user;
        await services.GetRequiredService<IFeatureChain<IUserFeatureContext>>().AddFeaturesAsync(new Context(user, services), default);
        return user;
    }

    /// <summary>Fires the owner's weather place change tokens.</summary>
    public void PlacesChanged() => Interlocked.Exchange(ref _changed, new()).Cancel();

    internal sealed class OpenedUser(Guid id, IFeatureCollection features, AsyncServiceScope scope) : IOpenTayOsUser
    {
        public Guid Id => id;
        public IFeatureCollection Features => features;
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
        public IServiceProvider Services => scope.ServiceProvider;

        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            // The scope also disposes the user it resolved as ITayOsUser.
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            await scope.ServiceProvider.GetRequiredService<FeatureHostLifetime>().DisposeAsync();
            await scope.DisposeAsync();
        }
    }

    private sealed class Holder
    {
        public ITayOsUser? User { get; set; }
    }

    private sealed record Fakes(IWeatherPlaces Places, WeatherTestUser Owner);

    private sealed class FakePlacesLink(Fakes fakes) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set(fakes.Places);
            return next();
        }
    }

    private sealed class Changes(WeatherTestUser owner) : IUserChanges
    {
        public IChangeToken Watch(ChangeTopic topic) => new CancellationChangeToken(owner._changed.Token);
    }

    private sealed class NoChanges : IOwnerChangePublisher
    {
        public void Publish(Guid ownerId, ChangeTopic topic) { }
    }

    private sealed record Context(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
    {
        public void Watch(ChangeTopic topic) { }
    }
}

/// <summary>Saved places held in memory; only listing and the unit are supported.</summary>
internal sealed class FakePlaces(IReadOnlyList<SavedWeatherPlace> places, TemperatureUnit? unit = null) : IWeatherPlaces
{
    public IReadOnlyList<SavedWeatherPlace> Places { get; set; } = places;
    public int Reads { get; private set; }

    public Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Places);
    }

    public Task<TemperatureUnit?> ReadUnitAsync(CancellationToken ct) => Task.FromResult(unit);
    public Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> RenameAsync(long id, string label, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> SetDefaultAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> ResumeAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> SetUnitAsync(TemperatureUnit unit, CancellationToken ct) => throw new NotSupportedException();
}
