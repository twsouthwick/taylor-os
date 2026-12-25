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
/// owner is bound. User scopes await <see cref="BuildAsync"/>; requests and circuits <see cref="Adopt"/> the user they open.
/// Resolving the user before then throws.
/// </summary>
internal sealed class TayOsUserHost(IServiceProvider services, ICurrentUser current,
    IEnumerable<IntegrationProvider> providers)
{
    private readonly Lock _gate = new();
    private Task? _build;
    private ITayOsUser? _user;

    public ITayOsUser User => Volatile.Read(ref _user) ?? throw new InvalidOperationException(
        "The Taylor OS user hasn't been opened for this scope. Open user scopes with CreateUserScopeAsync, or read the "
        + "user the request, circuit or job hands over, rather than resolving ITayOsUser.");

    /// <summary>Runs the user feature chain for the bound owner. Later calls return the first build.</summary>
    public Task BuildAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return _build ??= BuildCoreAsync(ct);
        }
    }

    /// <summary>
    /// Exposes a user that a request or circuit opened through <see cref="TayOsUsers"/> as this scope's user, so services
    /// that still resolve <see cref="ITayOsUser"/> see the same user the entry point hands to code. The opener keeps
    /// ownership and disposes it.
    /// </summary>
    public void Adopt(ITayOsUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.Id != current.User.Id)
            throw new UnauthorizedAccessException("A scope adopts only its own owner's user.");

        lock (_gate)
        {
            if (_build is not null)
                throw new InvalidOperationException("This scope's Taylor OS user is already set.");
            _build = Task.CompletedTask;
            Volatile.Write(ref _user, user);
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
        features.Set<IUserProviders>(new UserProviders(user, providers.ToDictionary(provider => provider.Id, StringComparer.Ordinal),
            services.GetRequiredService<IOwnerChangePublisher>()));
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
        /// <summary>Exposes each scope's <see cref="ITayOsUser"/>, which user scopes build and requests and circuits adopt.</summary>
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
