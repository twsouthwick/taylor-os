using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Plugins;

/// <summary>
/// Contributes <typeparamref name="TMarker"/> to the user while <see cref="HasAsync"/> holds for the owner. Binding only
/// watches <see cref="Topics"/>; the owner's data is read on the first <see cref="IUserPresence{TMarker}.RefreshAsync"/>
/// and again after one of the topics changes.
/// </summary>
public abstract class UserPresenceLink<TMarker>(IServiceProvider services) : IFeatureProvider<IUserFeatureContext>
    where TMarker : class
{
    private IServiceProvider Services => services;

    protected abstract IReadOnlyList<ChangeTopic> Topics { get; }
    protected abstract TMarker Marker { get; }

    /// <summary>Reads the owner's persisted state in <paramref name="services"/>, the user's scope.</summary>
    protected abstract Task<bool> HasAsync(IServiceProvider services, CancellationToken ct);

    public ValueTask AddFeaturesAsync(IUserFeatureContext context, CancellationToken ct)
    {
        foreach (var topic in Topics)
            context.Watch(topic);
        context.Host.Features.Set<IUserPresence<TMarker>>(new Presence(this, context.Host));
        return ValueTask.CompletedTask;
    }

    private sealed class Presence(UserPresenceLink<TMarker> link, ITayOsUser user) : IUserPresence<TMarker>
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private IChangeToken? _changed;

        public async Task RefreshAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _changed) is { HasChanged: false })
                return;
            await _gate.WaitAsync(ct);
            try
            {
                if (_changed is { HasChanged: false })
                    return;
                // Watch before reading, so a change that commits during the read fires the next refresh.
                var owner = link.Services.GetRequiredService<IOwnerChanges>();
                var changed = new CompositeChangeToken([.. link.Topics.Select(owner.Watch)]);
                var has = await link.HasAsync(link.Services, ct);
                user.Features.Set(has ? link.Marker : null);
                Volatile.Write(ref _changed, changed);
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}

public static class UserPresenceRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>Registers a module's <see cref="UserPresenceLink{TMarker}"/> on the user chain.</summary>
        public ITayOsBuilder AddUserPresence<TMarker, TLink>()
            where TMarker : class where TLink : UserPresenceLink<TMarker> =>
            tayOs.AddFeatureProvider<IUserFeatureContext, TLink>();
    }
}
