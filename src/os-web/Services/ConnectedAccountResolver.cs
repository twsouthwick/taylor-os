using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// Binds the current user's connected account for one job or request from its stored grant. Accounts aren't cached or
/// shared: each call reads the user's own grant and binds a new token source and features.
/// </summary>
internal sealed class ConnectedAccountResolver(
    AccountConnections accounts,
    ConnectedAccountSettings settings,
    ConnectedAccountScopes scopes,
    IDelegatedTokenRefresher tokenRefresher,
    IHttpClientFactory http,
    IServiceProvider services,
    TimeProvider time,
    IOwnerChanges changes,
    ILogger<ConnectedAccountResolver> logger) : IUserAccounts, IConnectedAccountBinder
{
    /// <summary>The client a bound account's features use to call the provider.</summary>
    internal const string HttpClientName = "TaylorOS.InboxSync";
    internal const long MaxResponseBytes = 16 * 1024 * 1024;

    public async Task<IReadOnlyList<ConnectedAccountSummary>> ListAsync(CancellationToken ct) =>
        await accounts.ListAsync(ct);

    public async Task<IConnectedAccount?> GetAsync(string alias, CancellationToken ct) =>
        (await ResolveAsync(alias, ct)).Account;

    public async Task<(IConnectedAccount? Account, bool ProviderUnavailable)> ResolveAsync(string alias, CancellationToken ct)
    {
        // Watch before reading, so a reconnect or setting change that commits during the read still fires the token.
        var changed = changes.Watch(ChangeTopic.Account(alias));
        var grant = await accounts.GetGrantAsync(alias, ct);
        if (grant is null || grant.ConnectionId != alias)
        {
            return (null, false);
        }
        var account = await BindAsync(grant, changed, ct);
        return (account, account is null);
    }

    public Task<IConnectedAccount?> BindAsync(AccountGrant grant, CancellationToken ct) =>
        BindAsync(grant, changes.Watch(ChangeTopic.Account(grant.ConnectionId)), ct);

    private async Task<IConnectedAccount?> BindAsync(AccountGrant grant, IChangeToken changed, CancellationToken ct)
    {
        if (services.GetKeyedService<IAccountProvider>(grant.Provider) is not { } provider)
        {
            return null;
        }

        var client = http.CreateClient(HttpClientName);
        var tokens = new DelegatedAccessTokens(accounts.GetStore(grant.Provider), settings, tokenRefresher, time, logger, grant, client);
        var features = new FeatureCollection();
        var isCurrentClient = settings.Find(grant.Provider)?.Provider.ClientId == grant.Tokens.ClientId;
        provider.BindFeatures(new AccountBinding(grant, tokens, client, feature => scopes.Allows(grant, feature), services,
            isCurrentClient), features);
        await ApplyPoliciesAsync(grant, features, ct);
        var requirements = scopes.MissingGrants(grant);
        if (requirements.Count > 0)
        {
            features.Set(new AccountFeatureGrantRequirements(requirements));
        }
        return new ConnectedAccount(grant.ConnectionId, provider.Kind,
            string.IsNullOrEmpty(grant.DisplayName) ? provider.Kind.Label : grant.DisplayName, new ReadOnlyFeatureCollection(features), changed);
    }

    // Removes each bound feature that a module's policy denies for this account, and records which, so a consumer can
    // report a denial rather than a missing capability.
    private async Task ApplyPoliciesAsync(AccountGrant grant, IFeatureCollection features, CancellationToken ct)
    {
        var policies = services.GetServices<IAccountFeaturePolicy>().ToArray();
        if (policies.Length == 0)
        {
            return;
        }

        var denied = new HashSet<Type>();
        foreach (var feature in features.Select(feature => feature.Key).ToArray())
        {
            foreach (var policy in policies)
            {
                if (!await policy.AllowsAsync(grant, feature, ct))
                {
                    features[feature] = null;
                    denied.Add(feature);
                    break;
                }
            }
        }
        if (denied.Count > 0)
        {
            features.Set(new AccountFeatureDenials(denied));
        }
    }

}

internal static class ConnectedAccountResolverExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers account binding, and the token refresher it uses, for the user feature and for jobs that already have a grant.</summary>
        public IServiceCollection AddConnectedAccountResolver()
        {
            services.TryAddSingleton<IDelegatedTokenRefresher, DelegatedTokenRefresher>();
            services.TryAddScoped<AccountConnections>();
            services.TryAddScoped<ConnectedAccountResolver>();
            services.TryAddScoped<IConnectedAccountBinder>(provider => provider.GetRequiredService<ConnectedAccountResolver>());
            services.TryAddScoped<IUserAccounts>(provider => provider.GetRequiredService<ConnectedAccountResolver>());
            services.TryAddScoped<IConnectedAccountRevisions, ConnectedAccountRevisions>();
            services.AddHttpClient(ConnectedAccountResolver.HttpClientName, client =>
                {
                    client.Timeout = TimeSpan.FromSeconds(30);
                    client.MaxResponseContentBufferSize = ConnectedAccountResolver.MaxResponseBytes;
                })
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
            return services;
        }
    }
}

internal sealed class ConnectedAccountRevisions(AccountConnections accounts, IConnectedAccountBinder binder)
    : IConnectedAccountRevisions
{
    public async Task<Guid?> ReadAsync<TFeature>(string alias, CancellationToken ct) where TFeature : class =>
        await accounts.GetGrantAsync(alias, ct) is { Revision: var revision } grant && grant.ConnectionId == alias
        && revision != Guid.Empty && await binder.BindAsync(grant, ct) is { } account && account.Alias == alias
        && account.Features.Get<TFeature>() is not null ? revision : null;
}

/// <summary>
/// Binds an account from a grant the caller already read, for jobs that also fence their writes on that grant's revision.
/// The caller must have read <paramref name="grant"/> in the same user scope. The account's change token starts
/// at binding, so a change between that read and binding is caught by the revision fence rather than the token.
/// </summary>
internal interface IConnectedAccountBinder
{
    /// <summary>
    /// Returns the bound account, or null when no provider is registered for the grant. Features a registered
    /// <see cref="IAccountFeaturePolicy"/> denies aren't bound.
    /// </summary>
    Task<IConnectedAccount?> BindAsync(AccountGrant grant, CancellationToken ct);
}

internal sealed record ConnectedAccount(string Alias, AccountProviderKind Provider, string DisplayName,
    IFeatureCollection Features, IChangeToken ChangeToken) : IConnectedAccount
{
    public override string ToString() => $"{nameof(ConnectedAccount)} {{ {Provider} }}";
}

/// <summary>Routes account operations to the stores registered in the current user's scope.</summary>
internal sealed class AccountConnections(IServiceProvider services, IEnumerable<AccountProviderDefinition> providers)
{
    public IProviderAccountStore GetStore(string provider) => services.GetRequiredKeyedService<IProviderAccountStore>(provider);

    private IEnumerable<string> ProviderIds =>
        providers.Select(provider => provider.Kind.Id).Order(StringComparer.Ordinal);

    public async Task<ConnectedAccountSummary[]> ListAsync(CancellationToken ct)
    {
        var accounts = new List<ConnectedAccountSummary>();
        foreach (var provider in ProviderIds)
        {
            accounts.AddRange(await GetStore(provider).ListAsync(ct));
        }
        return accounts.ToArray();
    }

    public Task<ReconnectTarget?> GetReconnectTargetAsync(string provider, string alias, CancellationToken ct) =>
        GetStore(provider).GetReconnectTargetAsync(alias, ct);

    public async Task<string?> RemoveAsync(string alias, CancellationToken ct)
    {
        foreach (var provider in ProviderIds)
        {
            if (await GetStore(provider).RemoveAsync(alias, ct))
            {
                return provider;
            }
        }
        return null;
    }

    public async Task<AccountGrant?> GetGrantAsync(string alias, CancellationToken ct)
    {
        foreach (var provider in ProviderIds)
        {
            if (await GetStore(provider).GetGrantAsync(alias, ct) is { } grant)
            {
                return grant;
            }
        }
        return null;
    }
}
