using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// Binds the current user's connected account from an already-read grant, through the account feature chain.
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
    ILogger<ConnectedAccountResolver> logger) : IConnectedAccountBinder
{
    /// <summary>The client a bound account's features use to call the provider.</summary>
    internal const string HttpClientName = "TaylorOS.InboxSync";
    internal const long MaxResponseBytes = 16 * 1024 * 1024;

    public Task<IConnectedAccount?> BindAsync(AccountGrant grant, CancellationToken ct) =>
        BindAsync(grant, changes.Watch(ChangeTopic.Account(grant.ConnectionId)), ct);

    public async Task<IConnectedAccount?> BindAsync(AccountGrant grant, IChangeToken changed, CancellationToken ct)
    {
        if (services.GetKeyedService<IAccountProvider>(grant.Provider) is not { } provider)
        {
            return null;
        }

        var client = http.CreateClient(HttpClientName);
        var tokens = new DelegatedAccessTokens(accounts.GetStore(grant.Provider), settings, tokenRefresher, time, logger, grant, client);
        var account = new ConnectedAccount(grant.ConnectionId, provider.Kind,
            string.IsNullOrEmpty(grant.DisplayName) ? provider.Kind.Label : grant.DisplayName, new FeatureCollection(), changed);
        account.Features.Set(new AccountAccess(grant.Access));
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
            tayOs.AddFeatureProvider<IUserFeatureContext, UserAccountLink>();
            services.TryAddSingleton<IDelegatedTokenRefresher, DelegatedTokenRefresher>();
            services.TryAddScoped<AccountConnections>();
            services.TryAddScoped<ConnectedAccountResolver>();
            services.TryAddScoped<IConnectedAccountBinder>(provider => provider.GetRequiredService<ConnectedAccountResolver>());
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

internal sealed class ConnectedAccountRevisions(AccountConnections accounts, IServiceProvider services, IOwnerChanges changes)
    : IConnectedAccountRevisions
{
    public async Task<Guid?> ReadAsync<TFeature>(string alias, CancellationToken ct) where TFeature : class
    {
        var (account, _, revision) = await ResolveAsync(alias, null, ct);
        return account?.Features.Get<TFeature>() is not null ? revision : null;
    }

    public async Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindAsync(string alias, Guid revision, CancellationToken ct)
    {
        var (account, status, _) = await ResolveAsync(alias, revision, ct);
        return (account, status);
    }

    internal async Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status, Guid? Revision)> ResolveAsync(
        string alias, Guid? expectedRevision, CancellationToken ct)
    {
        var changed = changes.Watch(ChangeTopic.Account(alias));
        if (await accounts.GetGrantAsync(alias, ct) is not { } grant || grant.ConnectionId != alias
            || grant.Revision == Guid.Empty)
        {
            return (null, AccountGrantBindingStatus.GrantMissing, null);
        }
        if (expectedRevision is { } revision && grant.Revision != revision)
        {
            return (null, AccountGrantBindingStatus.RevisionChanged, null);
        }

        var account = await services.GetRequiredService<IConnectedAccountBinder>().BindAsync(grant, changed, ct);
        return account switch
        {
            null => (null, AccountGrantBindingStatus.ProviderUnavailable, grant.Revision),
            _ when account.Alias == alias => (account, AccountGrantBindingStatus.Bound, grant.Revision),
            _ => (null, AccountGrantBindingStatus.GrantMissing, null)
        };
    }
}

/// <summary>
/// Binds an account from a grant the caller already read, through the same feature chain and with no further reads: a grant
/// from <see cref="IProviderAccountStore.LoadAllAsync"/>, or one a job read to fence its writes on the grant's revision.
/// The caller must have read the grant in the same user scope.
/// </summary>
internal interface IConnectedAccountBinder
{
    /// <summary>
    /// Returns the bound account, or null when no provider is registered for the grant. Features a link denies aren't bound.
    /// </summary>
    Task<IConnectedAccount?> BindAsync(AccountGrant grant, CancellationToken ct);

    /// <summary>Binds with an invalidation token which can include changes that occurred during the grant read.</summary>
    Task<IConnectedAccount?> BindAsync(AccountGrant grant, IChangeToken changed, CancellationToken ct);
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

    private readonly string[] _providerIds = [.. providers.Select(provider => provider.Kind.Id).Order(StringComparer.Ordinal)];

    public bool HasProviders => _providerIds.Length != 0;

    public async Task<IReadOnlyList<AccountGrant>> LoadAllAsync(CancellationToken ct)
    {
        var accounts = new List<AccountGrant>();
        foreach (var provider in _providerIds)
        {
            accounts.AddRange(await GetStore(provider).LoadAllAsync(ct));
        }
        return accounts;
    }

    public Task<ReconnectTarget?> GetReconnectTargetAsync(string provider, string alias, CancellationToken ct) =>
        GetStore(provider).GetReconnectTargetAsync(alias, ct);

    public async Task<string?> RemoveAsync(string alias, CancellationToken ct)
    {
        foreach (var provider in _providerIds)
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
        foreach (var provider in _providerIds)
        {
            if (await GetStore(provider).GetGrantAsync(alias, ct) is { } grant)
            {
                return grant;
            }
        }
        return null;
    }
}
