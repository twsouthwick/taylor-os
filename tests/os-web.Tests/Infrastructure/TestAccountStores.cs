using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>Gives users substitute provider account stores in place of the platform's.</summary>
internal static class TestAccountStores
{
    /// <summary>
    /// Replaces each opened user's store for a provider with <paramref name="stores"/>'s, keeping the platform's store
    /// where it returns null. Runs right after the platform's store link, before any owner link reads grants.
    /// </summary>
    public static ITayOsBuilder UseAccountStores(this ITayOsBuilder tayOs, Func<Guid, string, IProviderAccountStore?> stores)
    {
        tayOs.Builder.Services.AddSingleton(new Override(stores));
        return tayOs.AddFeatureProvider<IUserFeatureContext, Link>(int.MinValue + 1);
    }

    /// <summary>Sets <paramref name="features"/>' account stores to <paramref name="stores"/>, keyed by provider ID.</summary>
    public static IFeatureCollection WithAccountStores(this IFeatureCollection features,
        IReadOnlyDictionary<string, IProviderAccountStore> stores)
    {
        features.Set<IUserAccountStores>(new Stores((_, provider) => stores.GetValueOrDefault(provider), Guid.Empty, null));
        return features;
    }

    /// <summary>A user with <paramref name="owner"/>'s ID whose account stores are <paramref name="stores"/>.</summary>
    public static ITayOsUser User(Guid owner, IReadOnlyDictionary<string, IProviderAccountStore> stores)
    {
        var user = TestUsers.Features(owner);
        user.Features.WithAccountStores(stores);
        return user;
    }

    private sealed record Override(Func<Guid, string, IProviderAccountStore?> Stores);

    private sealed class Link(IEnumerable<Override> overrides) : IFeatureProvider<IUserFeatureContext>
    {
        private readonly Override[] _overrides = [.. overrides];

        private IProviderAccountStore? Find(Guid owner, string provider) =>
            _overrides.Select(entry => entry.Stores(owner, provider)).FirstOrDefault(store => store is not null);

        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            Func<Guid, string, IProviderAccountStore?> stores = Find;
            var features = context.Host.Features;
            features.Set<IUserAccountStores>(new Stores(stores, context.Host.Id, features.Get<IUserAccountStores>()));
            return next();
        }
    }

    private sealed class Stores(Func<Guid, string, IProviderAccountStore?> stores, Guid owner, IUserAccountStores? platform)
        : IUserAccountStores
    {
        public IProviderAccountStore? Get(string provider) => stores(owner, provider) ?? platform?.Get(provider);

        public ICredentialAccountStore? GetCredential(string provider) =>
            stores(owner, provider) as ICredentialAccountStore ?? platform?.GetCredential(provider);
    }
}
