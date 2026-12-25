using System.Collections.Concurrent;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// One user's provider account stores, each created for that user on first use. The platform's user link adds it before
/// every other user link runs; read a store with <c>user.AccountStore(provider)</c>.
/// </summary>
public interface IUserAccountStores
{
    /// <summary>The store for <paramref name="provider"/>'s grants, or null when no such account provider is registered.</summary>
    IProviderAccountStore? Get(string provider);

    /// <summary>The credential store for <paramref name="provider"/>, or null when it isn't a credential account provider.</summary>
    ICredentialAccountStore? GetCredential(string provider);
}

public static class UserAccountStoreExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>This user's store for <paramref name="provider"/>'s grants.</summary>
        /// <exception cref="InvalidOperationException">No account provider with that ID is registered.</exception>
        public IProviderAccountStore AccountStore(string provider) =>
            Stores(user).Get(provider)
            ?? throw new InvalidOperationException($"No account provider '{provider}' is registered.");

        /// <summary>This user's store for <paramref name="provider"/>'s server credentials.</summary>
        /// <exception cref="InvalidOperationException">No credential account provider with that ID is registered.</exception>
        public ICredentialAccountStore CredentialAccountStore(string provider) =>
            Stores(user).GetCredential(provider)
            ?? throw new InvalidOperationException($"No credential account provider '{provider}' is registered.");
    }

    private static IUserAccountStores Stores(ITayOsUser user) => user.Features.Get<IUserAccountStores>()
        ?? throw new InvalidOperationException("The Taylor OS user has no account stores.");
}

/// <summary>How the platform creates one provider's store for a user.</summary>
internal sealed record AccountStoreRegistration(string Provider, bool Credentials,
    Func<IServiceProvider, ITayOsUser, IProviderAccountStore> Create);

/// <summary>Adds the user's account stores before any other user link, so owner links can read grants through them.</summary>
internal sealed class UserAccountStoresLink(IEnumerable<AccountStoreRegistration> registrations) : IFeatureProvider<IUserFeatureContext>
{
    /// <summary>Runs before every ordinary user link.</summary>
    internal const int Order = int.MinValue;

    private readonly Dictionary<string, AccountStoreRegistration> _registrations =
        registrations.DistinctBy(registration => registration.Provider, StringComparer.Ordinal)
            .ToDictionary(registration => registration.Provider, StringComparer.Ordinal);

    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Host.Features.Set<IUserAccountStores>(new Stores(_registrations, context.Host, context.Services));
        return next();
    }

    private sealed class Stores(IReadOnlyDictionary<string, AccountStoreRegistration> registrations, ITayOsUser user,
        IServiceProvider services) : IUserAccountStores
    {
        private readonly ConcurrentDictionary<string, Lazy<IProviderAccountStore>> _stores = new(StringComparer.Ordinal);

        public IProviderAccountStore? Get(string provider) =>
            registrations.TryGetValue(provider, out var registration)
                ? _stores.GetOrAdd(provider, _ => new(() => registration.Create(services, user))).Value
                : null;

        public ICredentialAccountStore? GetCredential(string provider) =>
            registrations.TryGetValue(provider, out var registration) && registration.Credentials
                ? (ICredentialAccountStore)Get(provider)!
                : null;
    }
}
