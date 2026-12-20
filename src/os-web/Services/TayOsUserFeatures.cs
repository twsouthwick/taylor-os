using System.Collections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

internal static class TayOsUserFeatures
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Builds each request's, circuit's or job's <see cref="ITayOsUser"/> from the registered contributors.</summary>
        public ITayOsBuilder AddUserFeatures()
        {
            builder.AddUserFeatureContributor<PlatformFeatures>();
            builder.Builder.Services.TryAddScoped<ITayOsUser>(services =>
            {
                var id = services.GetRequiredService<ICurrentUser>().User.Id;
                var changes = services.GetRequiredService<IOwnerChanges>();
                var changed = new CompositeChangeToken([changes.Watch(ChangeTopic.Account()), changes.Watch(ChangeTopic.FeedSources)]);
                var features = new UserBuilder(id);
                foreach (var contributor in services.GetServices<IUserFeatureContributor>())
                {
                    contributor.Contribute(features);
                }
                return new User(id, features.Freeze(), changed);
            });
            return builder;
        }
    }

    private sealed record User(Guid Id, IFeatureCollection Features, IChangeToken ChangeToken) : ITayOsUser;

    private sealed class PlatformFeatures(IServiceProvider services) : IUserFeatureContributor
    {
        public void Contribute(ITayOsUserBuilder user)
        {
            user.AddFeature<IUserAccounts>(services.GetRequiredService<ConnectedAccountResolver>);
            user.AddFeature<IUserFeeds>(services.GetRequiredService<IUserFeeds>);
        }
    }

    private sealed class UserBuilder(Guid id) : ITayOsUserBuilder
    {
        private readonly Dictionary<Type, Lazy<object>> _features = [];

        public Guid Id => id;

        public void AddFeature<TFeature>(Func<TFeature> create) where TFeature : class =>
            _features.Add(typeof(TFeature), new Lazy<object>(() => create()));

        internal IFeatureCollection Freeze() => new UserFeatures(new(_features));
    }

    private sealed class UserFeatures(Dictionary<Type, Lazy<object>> features) : IFeatureCollection
    {
        public bool IsReadOnly => true;
        public int Revision => 0;

        public object? this[Type key]
        {
            get => features.GetValueOrDefault(key)?.Value;
            set => throw ReadOnly();
        }

        public TFeature? Get<TFeature>() => (TFeature?)this[typeof(TFeature)];
        public void Set<TFeature>(TFeature? instance) => throw ReadOnly();
        public IEnumerator<KeyValuePair<Type, object>> GetEnumerator() =>
            features.Select(pair => KeyValuePair.Create(pair.Key, pair.Value.Value)).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        private static InvalidOperationException ReadOnly() => new("The user's features are read-only.");
    }
}
