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
    ConnectedAccountSettings settings,
    ConnectedAccountScopes scopes,
    IDelegatedTokenRefresher tokenRefresher,
    IHttpClientFactory http,
    IServiceProvider services,
    IFeatureChain<IAccountFeatureContext> chain,
    TimeProvider time,
    ILogger<ConnectedAccountResolver> logger) : IConnectedAccountBinder
{
    /// <summary>The client a bound account's features use to call the provider.</summary>
    internal const string HttpClientName = "TaylorOS.InboxSync";
    internal const long MaxResponseBytes = 16 * 1024 * 1024;

    public async Task<IConnectedAccount?> BindAsync(ITayOsUser user, AccountGrant grant, IChangeToken changed, CancellationToken ct)
    {
        if ((grant.LocalProvider ?? settings.Kind(grant.Provider)) is not { } kind)
            return null;

        var policy = user.Providers;
        var registration = new IntegrationProvider(kind.Id, kind.Label);
        Task CheckProviderAsync(CancellationToken token) => policy.RequireEnabledAsync(registration, token);
        await CheckProviderAsync(ct);

        if (grant.LocalProvider is null)
        {
            if (services.GetKeyedService<IAccountProvider>(grant.Provider) is not { } provider)
                return null;
            kind = provider.Kind;
        }

        var account = new ConnectedAccount(grant.ConnectionId, kind,
            string.IsNullOrEmpty(grant.DisplayName) ? kind.Label : grant.DisplayName,
            services.GetRequiredService<FeatureHostLifetime>().CreateFeatures(), changed);
        account.Features.Set(new AccountAccess(grant.Access));
        try
        {
            IAccountFeatureContext context;
            HttpClient? client = null;
            if (grant.LocalProvider is not null)
            {
                account.Features.Set(new LocalAccount());
                context = new AccountFeatureContext(account, grant, null, null, scopes, services, false);
            }
            else if (grant.Credential is { } credential)
            {
                var store = user.CredentialAccountStore(grant.Provider);
                client = services.GetRequiredService<CredentialAccountHttp>().Create(credential,
                    token => store.MarkCredentialRejectedAsync(grant.ConnectionId, grant.Revision, token), grant.CredentialRejected,
                    CheckProviderAsync);
                context = new AccountFeatureContext(account, grant, null, client, scopes, services, false);
                if (grant.CredentialRejected)
                    account.Features.Set(new AccountCredentialUpdateRequired());
            }
            else
            {
                client = http.CreateClient(HttpClientName);
                var tokens = new DelegatedAccessTokens(user.AccountStore(grant.Provider), settings, tokenRefresher, time, logger, grant, client,
                    CheckProviderAsync);
                var isCurrentClient = settings.Find(grant.Provider)?.Provider.ClientId == grant.Tokens.ClientId;
                context = new AccountFeatureContext(account, grant, tokens, client, scopes, services, isCurrentClient);
            }
            if (client is not null)
                context.RegisterForDispose(new OwnedClient(client));
            await chain.AddFeaturesAsync(context, ct);
            return account;
        }
        catch
        {
            await FeatureHostLifetime.ReleaseAsync(account);
            throw;
        }
    }

    private sealed class OwnedClient(HttpClient client) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The context one account's feature chain runs with. Only the chain sees it.</summary>
internal sealed class AccountFeatureContext(IConnectedAccount account, AccountGrant grant, IAccessTokenSource? tokens,
    HttpClient? http, ConnectedAccountScopes scopes, IServiceProvider services, bool isCurrentClient) : IAccountFeatureContext
{
    public IConnectedAccount Host => account;
    public IServiceProvider Services => services;
    public ConnectedAccountAccess Access => grant.Access;
    public Guid Revision => grant.Revision;
    public IAccessTokenSource Tokens => tokens ?? throw new InvalidOperationException("This account does not use delegated tokens.");
    public HttpClient Http => http ?? throw new InvalidOperationException("This account has no provider HTTP client.");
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
/// Removes covered features the grant doesn't allow after every ordinary link has returned.
/// </summary>
internal sealed class AccountGrantScopeFilter(ConnectedAccountScopes scopes) : IFeatureProvider<IAccountFeatureContext>
{
    public async ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        await next();
        var features = context.Host.Features;
        foreach (var feature in features.Select(pair => pair.Key).ToArray())
        {
            if (scopes.Covers(feature) && !context.Allows(feature))
            {
                features[feature] = null;
            }
        }
    }
}

/// <summary>Records the features the account's provider requests scopes for that its grant doesn't allow.</summary>
internal sealed class AccountGrantRequirements(ConnectedAccountScopes scopes) : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var requirements = scopes.MissingGrants(context.Host.Provider.Id, context.Access);
        if (requirements.Count > 0)
        {
            context.Host.Features.Set(new AccountFeatureGrantRequirements(requirements));
        }
        return next();
    }
}

internal static class ConnectedAccountResolverExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Routes a built scope's account operations to its user's stores.</summary>
        public IServiceCollection AddAccountConnections()
        {
            services.TryAddScoped(provider => new AccountConnections(provider.GetRequiredService<ITayOsUser>,
                provider.GetServices<AccountProviderDefinition>(), provider.GetServices<ILocalAccountSource>()));
            return services;
        }
    }

    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers account binding, its own links of the account feature chain and the token refresher it uses, for the
        /// user feature and for jobs that already have a grant.
        /// </summary>
        public ITayOsBuilder AddConnectedAccountResolver()
        {
            var services = tayOs.Builder.Services;
            tayOs.AddFeaturePolicy<IAccountFeatureContext, AccountGrantScopeFilter>();
            tayOs.AddFeatureProvider<IAccountFeatureContext, AccountGrantRequirements>();
            tayOs.AddFeatureProvider<IUserFeatureContext, UserAccountLink>();
            services.TryAddSingleton<IDelegatedTokenRefresher, DelegatedTokenRefresher>();
            services.AddAccountConnections();
            services.TryAddScoped<ConnectedAccountResolver>();
            services.TryAddScoped<IConnectedAccountBinder>(provider => provider.GetRequiredService<ConnectedAccountResolver>());
            services.TryAddScoped<IConnectedAccountRevisions, ConnectedAccountRevisions>();
            services.TryAddSingleton<CredentialAccountHttp>();
            services.AddHttpClient(CredentialAccountHttp.ClientName)
                .ConfigurePrimaryHttpMessageHandler(CredentialAccountHttp.CreateTransport)
                .RemoveAllLoggers();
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

internal sealed class ConnectedAccountRevisions(IEnumerable<AccountProviderDefinition> providers, IConnectedAccountBinder binder,
    IEnumerable<ILocalAccountSource>? local = null)
    : IConnectedAccountRevisions
{
    public async Task<Guid?> ReadAsync<TFeature>(ITayOsUser user, string alias, CancellationToken ct) where TFeature : class
    {
        IConnectedAccount? account;
        Guid? revision;
        try
        {
            (account, _, revision) = await ResolveAsync(user, alias, null, ct);
        }
        catch (ProviderDisabledException)
        {
            return null;
        }
        if (account is null)
            return null;

        try
        {
            return account.Features.Get<TFeature>() is not null ? revision : null;
        }
        finally
        {
            await FeatureHostLifetime.ReleaseAsync(account);
        }
    }

    public async Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindAsync(ITayOsUser user, string alias,
        Guid revision, CancellationToken ct)
    {
        var (account, status, _) = await ResolveAsync(user, alias, revision, ct);
        return (account, status);
    }

    internal async Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status, Guid? Revision)> ResolveAsync(
        ITayOsUser user, string alias, Guid? expectedRevision, CancellationToken ct)
    {
        var accounts = new AccountConnections(user, providers, local);
        var changed = user.Changes.Watch(ChangeTopic.Account(alias));
        if (await accounts.GetGrantAsync(alias, ct) is not { } grant || grant.ConnectionId != alias
            || grant.Revision == Guid.Empty)
        {
            return (null, AccountGrantBindingStatus.GrantMissing, null);
        }
        if (expectedRevision is { } revision && grant.Revision != revision)
        {
            return (null, AccountGrantBindingStatus.RevisionChanged, null);
        }

        var account = await binder.BindAsync(user, grant, changed, ct);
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
    /// Binds for <paramref name="user"/>, returning null when no provider is registered. A grant denied by a link
    /// does not receive the corresponding feature.
    /// </summary>
    Task<IConnectedAccount?> BindAsync(ITayOsUser user, AccountGrant grant, IChangeToken changed, CancellationToken ct);
}

internal sealed record ConnectedAccount(string Alias, AccountProviderKind Provider, string DisplayName,
    IFeatureCollection Features, IChangeToken ChangeToken) : IConnectedAccount
{
    public override string ToString() => $"{nameof(ConnectedAccount)} {{ {Provider} }}";
}

/// <summary>
/// Routes account operations to one user's provider account stores. The user is read on the first operation, so an
/// endpoint can take this before it checks the request's owner.
/// </summary>
internal sealed class AccountConnections(Func<ITayOsUser> user, IEnumerable<AccountProviderDefinition> providers,
    IEnumerable<ILocalAccountSource>? local = null)
{
    public AccountConnections(ITayOsUser user, IEnumerable<AccountProviderDefinition> providers,
        IEnumerable<ILocalAccountSource>? local = null) : this(() => user, providers, local)
    {
    }

    public IProviderAccountStore GetStore(string provider) => user().AccountStore(provider);

    public ICredentialAccountStore GetCredentialStore(string provider) => user().CredentialAccountStore(provider);

    private readonly string[] _providerIds = [.. providers.Select(provider => provider.Kind.Id).Order(StringComparer.Ordinal)];
    private readonly ILocalAccountSource[] _local = [.. local ?? []];

    public bool HasProviders => _providerIds.Length != 0 || _local.Length != 0;

    public async Task<IReadOnlyList<AccountGrant>> LoadAllAsync(CancellationToken ct)
    {
        var accounts = new List<AccountGrant>();
        foreach (var provider in _providerIds)
        {
            accounts.AddRange(await GetStore(provider).LoadAllAsync(ct));
        }
        foreach (var source in _local)
        {
            accounts.AddRange(await source.ReadAsync(user(), null, ct));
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
        foreach (var source in _local)
        {
            if ((await source.ReadAsync(user(), alias, ct)).SingleOrDefault() is { } grant)
                return grant;
        }
        return null;
    }
}
