using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// Binds the current user's connected account for one job or request from its stored grant. Accounts aren't cached or
/// shared: each call reads the user's own grant, builds the account with empty features and runs the account feature
/// chain with a new token source.
/// </summary>
internal sealed class ConnectedAccountResolver(
    AccountConnections accounts,
    ConnectedAccountSettings settings,
    ConnectedAccountScopes scopes,
    IDelegatedTokenRefresher tokenRefresher,
    IHttpClientFactory http,
    IServiceProvider services,
    IFeatureChain<IAccountFeatureContext> chain,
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
        var account = new ConnectedAccount(grant.ConnectionId, provider.Kind,
            string.IsNullOrEmpty(grant.DisplayName) ? provider.Kind.Label : grant.DisplayName, new FeatureCollection(), changed);
        var isCurrentClient = settings.Find(grant.Provider)?.Provider.ClientId == grant.Tokens.ClientId;
        var context = new AccountFeatureContext(account, grant, tokens, client, scopes, services, isCurrentClient);
        await chain.AddFeaturesAsync(context, ct);
        // The scope filter is the chain's terminal link: it runs after every registered link, whatever its order.
        await new AccountGrantScopeFilter(scopes).AddFeaturesAsync(context, ct);
        return account;
    }
}

/// <summary>The context one account's feature chain runs with. Only the chain sees it.</summary>
internal sealed class AccountFeatureContext(IConnectedAccount account, AccountGrant grant, IAccessTokenSource tokens,
    HttpClient http, ConnectedAccountScopes scopes, IServiceProvider services, bool isCurrentClient) : IAccountFeatureContext
{
    public IConnectedAccount Host => account;
    public IServiceProvider Services => services;
    public ConnectedAccountAccess Access => grant.Access;
    public Guid Revision => grant.Revision;
    public IAccessTokenSource Tokens => tokens;
    public HttpClient Http => http;
    public bool IsCurrentClient => isCurrentClient;

    public bool Allows(Type feature) => scopes.Allows(grant.Provider, grant.Access, feature);

    /// <summary>The stored grant, for the host and its tests only; links never see it.</summary>
    internal AccountGrant Grant => grant;

    // Only the exact row type matches, so a base type or object can't read another provider's row.
    public TRow? ProviderRow<TRow>() where TRow : class =>
        grant.ProviderRow is { } row && row.GetType() == typeof(TRow) ? (TRow)row : null;

    public override string ToString() => $"{nameof(AccountFeatureContext)} {{ {account.Provider} }}";
}

/// <summary>
/// The account chain's terminal link, which binding runs after every registered link. It removes every feature that a registered scope request covers but the account's grant doesn't allow, so a
/// link can't bind a feature the owner didn't grant. Markers, and features no scope request covers, stay.
/// </summary>
internal sealed class AccountGrantScopeFilter(ConnectedAccountScopes scopes) : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, CancellationToken ct)
    {
        var features = context.Host.Features;
        foreach (var feature in features.Select(pair => pair.Key).ToArray())
        {
            if (scopes.Covers(feature) && !context.Allows(feature))
            {
                features[feature] = null;
            }
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>Records the features the account's provider requests scopes for that its grant doesn't allow.</summary>
internal sealed class AccountGrantRequirements(ConnectedAccountScopes scopes) : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, CancellationToken ct)
    {
        var requirements = scopes.MissingGrants(context.Host.Provider.Id, context.Access);
        if (requirements.Count > 0)
        {
            context.Host.Features.Set(new AccountFeatureGrantRequirements(requirements));
        }
        return ValueTask.CompletedTask;
    }
}

internal static class ConnectedAccountResolverExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers account binding, its own links of the account feature chain and the token refresher it uses, for the
        /// user feature and for jobs that already have a grant.
        /// </summary>
        public ITayOsBuilder AddConnectedAccountResolver()
        {
            var services = tayOs.Builder.Services;
            tayOs.AddFeatureProvider<IAccountFeatureContext, AccountGrantRequirements>();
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
            return tayOs;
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
/// Binds an account from a grant the caller already read, through the same feature chain and with no further reads: a grant
/// from <see cref="IProviderAccountStore.LoadAllAsync"/>, or one a job read to fence its writes on the grant's revision.
/// The caller must have read <paramref name="grant"/> in the same user scope. The account's change token starts
/// at binding, so a change between that read and binding is caught by the revision fence rather than the token.
/// </summary>
internal interface IConnectedAccountBinder
{
    /// <summary>
    /// Returns the bound account, or null when no provider is registered for the grant. Features a link denies aren't bound.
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
