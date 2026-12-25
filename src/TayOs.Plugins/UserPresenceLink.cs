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
public abstract class UserPresenceLink<TMarker> : IFeatureProvider<IUserFeatureContext>
    where TMarker : class
{
    protected abstract IReadOnlyList<ChangeTopic> Topics { get; }
    protected abstract TMarker Marker { get; }

    /// <summary>Reads the owner's persisted state in <paramref name="services"/>, the user's scope.</summary>
    protected virtual Task<bool> HasAsync(IServiceProvider services, CancellationToken ct) =>
        throw new NotSupportedException($"{GetType().Name} must override a HasAsync overload.");

    /// <summary>Reads <paramref name="user"/>'s persisted state, such as through <c>user.Data</c>.</summary>
    protected virtual Task<bool> HasAsync(ITayOsUser user, IServiceProvider services, CancellationToken ct) =>
        HasAsync(services, ct);

    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        foreach (var topic in Topics)
            context.Watch(topic);
        context.Host.Features.Set<IUserPresence<TMarker>>(new Presence(this, context.Host, context.Services));
        return next();
    }

    private sealed class Presence(UserPresenceLink<TMarker> link, ITayOsUser user, IServiceProvider services) : IUserPresence<TMarker>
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
                var owner = services.GetRequiredService<IOwnerChanges>();
                var changed = new CompositeChangeToken([.. link.Topics.Select(owner.Watch)]);
                var has = await link.HasAsync(user, services, ct);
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
