using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>
/// Builds a scope's <see cref="ITayOsUser"/> once, through the <see cref="IUserFeatureContext"/> chain, after the scope's
/// owner is bound. User scopes, requests and circuits await <see cref="BuildAsync"/>; resolving the user before then throws.
/// Long-lived scopes call <see cref="RefreshAsync"/> to rebuild the same user's features after its change token fires.
/// </summary>
internal sealed class TayOsUserHost(IServiceProvider services, ICurrentUser current, IOwnerChanges changes) : ITayOsUserRefresh
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private Task? _build;
    private BuiltUser? _user;

    public ITayOsUser User => Volatile.Read(ref _user) ?? throw new InvalidOperationException(
        "The Taylor OS user hasn't been built for this scope. Open user scopes with CreateUserScopeAsync, or bind the "
        + "owner through the request or circuit, before resolving ITayOsUser.");

    /// <summary>Runs the user feature chain for the bound owner. Later calls return the first build.</summary>
    public Task BuildAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return _build ??= BuildCoreAsync(ct);
        }
    }

    /// <summary>
    /// Reruns the chain into a new collection once the user's change token has fired, then swaps its features into the
    /// existing user, so services that already hold the user see the rebuilt entries. Does nothing before the first build.
    /// </summary>
    public async ValueTask RefreshAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _user) is not { ChangeToken.HasChanged: true })
        {
            return;
        }

        await _refresh.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _user) is { ChangeToken.HasChanged: true } user)
            {
                user.Replace(await RunChainAsync(user.Id, ct));
            }
        }
        finally
        {
            _refresh.Release();
        }
    }

    private async Task BuildCoreAsync(CancellationToken ct) =>
        Volatile.Write(ref _user, await RunChainAsync(current.User.Id, ct));

    private async Task<BuiltUser> RunChainAsync(Guid id, CancellationToken ct)
    {
        // Watch before the links read, so a change that commits while the user is built still fires the token.
        var changed = new CompositeChangeToken([changes.Watch(ChangeTopic.Account()), changes.Watch(ChangeTopic.FeedSources)]);
        var user = new BuiltUser(id, new FeatureCollection(), changed);
        if (services.GetService<IFeatureChain<IUserFeatureContext>>() is { } chain)
        {
            await chain.AddFeaturesAsync(new Context(user, services), ct);
        }
        return user;
    }

    private sealed class BuiltUser(Guid id, IFeatureCollection features, IChangeToken changed) : ITayOsUser
    {
        private IChangeToken _changed = changed;

        public Guid Id => id;
        public IFeatureCollection Features => features;
        public IChangeToken ChangeToken => Volatile.Read(ref _changed);

        /// <summary>Makes this user's features match <paramref name="rebuilt"/>'s, slot by slot, and takes its token.</summary>
        public void Replace(BuiltUser rebuilt)
        {
            var current = features.Select(feature => feature.Key).ToArray();
            foreach (var type in current)
            {
                if (rebuilt.Features[type] is null)
                {
                    features[type] = null;
                }
            }
            foreach (var (type, feature) in rebuilt.Features.ToArray())
            {
                features[type] = feature;
            }
            Volatile.Write(ref _changed, rebuilt.ChangeToken);
        }
    }

    private sealed record Context(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext;
}

internal static class TayOsUserHostExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Exposes each scope's built <see cref="ITayOsUser"/>, which user scopes, requests and circuits build when they bind their owner.</summary>
        public IServiceCollection AddTayOsUserHost()
        {
            services.TryAddScoped<TayOsUserHost>();
            services.TryAddScoped<ITayOsUser>(provider => provider.GetRequiredService<TayOsUserHost>().User);
            services.TryAddScoped<ITayOsUserRefresh>(provider => provider.GetRequiredService<TayOsUserHost>());
            return services;
        }
    }
}
