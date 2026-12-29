using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>
/// Builds a user for the owner explicitly supplied by the opener, through the <see cref="IUserFeatureContext"/> chain.
/// </summary>
internal sealed class TayOsUserHost(IServiceProvider services, IEnumerable<IntegrationProvider> providers,
    IEnumerable<IntegrationProviderHostSetting> hostSettings)
{
    private readonly IReadOnlySet<string> _unconfigured = hostSettings.Where(setting => !setting.Configured)
        .Select(setting => setting.ProviderId).ToHashSet(StringComparer.Ordinal);

    public async Task<ITayOsUser> BuildAsync(Guid id, CancellationToken ct)
    {
        var features = services.GetRequiredService<FeatureHostLifetime>().CreateFeatures();
        // Seed the owner-bound data and changes first, so every link reads its owner's state through the user.
        var changes = new OwnerUserChanges(id, services.GetRequiredService<OwnerChanges>());
        features.Set<IUserChanges>(changes);
        if (services.GetService<IDbContextFactory<TayOsDbContext>>() is { } contexts)
            features.Set<IUserData>(new OwnerUserData(id, contexts));

        var user = new BuiltUser(id, changes, features);
        features.Set<IUserProviders>(new UserProviders(user, providers.ToDictionary(provider => provider.Id, StringComparer.Ordinal),
            services.GetRequiredService<IOwnerChangePublisher>(), _unconfigured));
        if (services.GetService<IFeatureChain<IUserFeatureContext>>() is { } chain)
        {
            await chain.AddFeaturesAsync(new Context(user, services), ct);
        }
        return user;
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
        /// <summary>Registers the user feature builder and its scope lifetime.</summary>
        public IServiceCollection AddTayOsUserHost()
        {
            services.TryAddSingleton<TayOsUsers, ScopedTayOsUsers>();
            services.TryAddScoped<TayOsUserHost>();
            services.AddFeatureHostLifetime();
            services.AddOwnerChanges();
            return services;
        }
    }
}
