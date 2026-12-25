using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>
/// Builds a scope's <see cref="ITayOsUser"/> once, through the <see cref="IUserFeatureContext"/> chain, after the scope's
/// owner is bound. User scopes, requests and circuits await <see cref="BuildAsync"/>; resolving the user before then throws.
/// </summary>
internal sealed class TayOsUserHost(IServiceProvider services, ICurrentUser current)
{
    private readonly Lock _gate = new();
    private Task? _build;
    private ITayOsUser? _user;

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

    private async Task BuildCoreAsync(CancellationToken ct)
    {
        var id = current.User.Id;
        var features = services.GetRequiredService<FeatureHostLifetime>().CreateFeatures();
        // Seed the owner-bound data and changes first, so every link reads its owner's state through the user.
        var changes = new OwnerUserChanges(id, services.GetRequiredService<OwnerChanges>());
        features.Set<IUserChanges>(changes);
        if (services.GetService<IDbContextFactory<TayOsDbContext>>() is { } contexts)
            features.Set<IUserData>(new OwnerUserData(id, contexts));

        var user = new BuiltUser(id, changes, features);
        if (services.GetService<IFeatureChain<IUserFeatureContext>>() is { } chain)
        {
            await chain.AddFeaturesAsync(new Context(user, services), ct);
        }
        Volatile.Write(ref _user, user);
    }

    private sealed class BuiltUser(Guid id, IUserChanges changes, IFeatureCollection features) : ITayOsUser
    {
        private readonly Lock _gate = new();
        private readonly HashSet<ChangeTopic> _topics = [];

        public Guid Id => id;
        public IFeatureCollection Features => features;

        public IChangeToken ChangeToken
        {
            get
            {
                lock (_gate)
                    return new CompositeChangeToken([.. _topics.Select(changes.Watch)]);
            }
        }

        public void Watch(ChangeTopic topic)
        {
            lock (_gate)
                _topics.Add(topic);
        }
    }

    private sealed class Context(BuiltUser user, IServiceProvider services) : IUserFeatureContext
    {
        public ITayOsUser Host => user;
        public IServiceProvider Services => services;
        public void Watch(ChangeTopic topic) => user.Watch(topic);
    }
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
            services.AddFeatureHostLifetime();
            services.AddOwnerChanges();
            return services;
        }
    }
}
