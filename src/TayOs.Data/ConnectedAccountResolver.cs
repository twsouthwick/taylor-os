using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// Binds the current user's connected account from an already-read grant, through the account feature chain.
/// </summary>
internal sealed class ConnectedAccountResolver(
    IEnumerable<AccountProviderDefinition> providers,
    ConnectedAccountScopes scopes,
    IAccountBindingClients clients,
    IServiceProvider services,
    IFeatureChain<IAccountFeatureContext> chain,
    TimeProvider time) : IConnectedAccountBinder
{
    public async Task<IConnectedAccount?> BindAsync(ITayOsUser user, AccountGrant grant, IChangeToken changed, CancellationToken ct)
    {
        if ((grant.LocalProvider ?? providers.SingleOrDefault(provider => provider.Kind.Id == grant.Provider)?.Kind) is not { } kind)
            return null;

        if (grant.IsUnreadable)
        {
            var unreadable = CreateAccount(kind);
            unreadable.Features.Set(new AccountGrantUnreadable(grant.Access));
            // The data-use link doesn't run without a readable grant, so the declared retention is kept here.
            if (services.GetService<IOptions<AccountDataUseOptions>>()?.Value.For(kind.Id) is { } use
                && use != AccountDataUse.Unrestricted)
                unreadable.Features.Set(use);
            return unreadable;
        }

        grant = grant with { Access = grant.Access & scopes.Supported(grant.Provider) };
        var policy = user.Providers;
        var registration = new IntegrationProvider(kind.Id, kind.Label);
        await policy.RequireEnabledAsync(registration, ct);

        async Task CheckConnectionAsync(CancellationToken token)
        {
            await policy.RequireEnabledAsync(registration, token);
            var target = await user.AccountStore(grant.Provider).GetReconnectTargetAsync(grant.ConnectionId, token);
            if (target is null)
                throw new AccountProviderException(AccountProviderFailure.NotFound);
            if (target.Revision != grant.Revision)
                throw new AccountProviderException(AccountProviderFailure.ConnectionChanged);
            if (target.CredentialRejected)
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }

        IAccountProvider? provider = null;
        if (grant.LocalProvider is null)
        {
            provider = services.GetKeyedService<IAccountProvider>(grant.Provider);
            if (provider is null)
                return null;
            kind = provider.Kind;
        }

        var account = CreateAccount(kind);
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
                client = clients.CreateCredentialClient(user.Id, grant, credential, provider as ICredentialAccountProvider,
                    token => store.MarkCredentialRejectedAsync(grant.ConnectionId, grant.Revision, token), grant.CredentialRejected,
                    CheckConnectionAsync);
                var socket = clients.CreateCredentialSocketConnector(grant, credential, provider as ICredentialAccountProvider,
                    token => store.MarkCredentialRejectedAsync(grant.ConnectionId, grant.Revision, token), grant.CredentialRejected,
                    CheckConnectionAsync);
                context = new AccountFeatureContext(account, grant, null, client, scopes, services, false) { Socket = socket };
                if (socket is IAsyncDisposable ownedSocket)
                    context.RegisterForDispose(ownedSocket);
                if (credential.ExpiresAtUtc is not null || provider is ICredentialAccountProvider { UsesKey: true })
                    account.Features.Set(new AccountKeyCredential(credential.ExpiresAtUtc, time));
                if (grant.CredentialRejected || credential.ExpiresAtUtc <= time.GetUtcNow())
                    account.Features.Set(new AccountCredentialUpdateRequired());
                if (credential.ConfirmedAddress is not null && credential.Address.Scheme == "http")
                    account.Features.Set(new AccountCredentialUsesHttp());
            }
            else
            {
                var (delegatedClient, tokens, isCurrentClient) =
                    clients.CreateDelegatedClient(user.AccountStore(grant.Provider), grant, CheckConnectionAsync);
                client = delegatedClient;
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

        ConnectedAccount CreateAccount(AccountProviderKind providerKind) => new(grant.ConnectionId, providerKind,
            string.IsNullOrEmpty(grant.DisplayName) ? providerKind.Label : grant.DisplayName,
            services.GetRequiredService<FeatureHostLifetime>().CreateFeatures(), changed);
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

internal interface IAccountBindingClients
{
    HttpClient CreateCredentialClient(Guid owner, AccountGrant grant, ServerAccountCredential credential,
        ICredentialAccountProvider? provider, Func<CancellationToken, Task> rejected, bool needsUpdate,
        Func<CancellationToken, Task> checkConnection);

    /// <summary>Creates the host-owned socket connector for a credential account, or null when it can't have one.</summary>
    ICredentialSocketConnector? CreateCredentialSocketConnector(AccountGrant grant, ServerAccountCredential credential,
        ICredentialAccountProvider? provider, Func<CancellationToken, Task> rejected, bool needsUpdate,
        Func<CancellationToken, Task> checkConnection);

    (HttpClient Client, IAccessTokenSource Tokens, bool IsCurrentClient) CreateDelegatedClient(
        IProviderAccountStore store, AccountGrant grant, Func<CancellationToken, Task> checkConnection);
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

    /// <summary>The credential account's socket connector, which <see cref="CredentialSocketLink"/> exposes to provider links.</summary>
    internal ICredentialSocketConnector? Socket { get; init; }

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

/// <summary>
/// Exposes a credential account's host-owned socket connector to the provider links inside it, then removes it, so only
/// features those links bind can use it.
/// </summary>
internal sealed class CredentialSocketLink : IFeatureProvider<IAccountFeatureContext>
{
    internal const int Order = -1000;

    public async ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context is not AccountFeatureContext { Socket: { } socket })
        {
            await next();
            return;
        }

        var features = context.Host.Features;
        features.Set(socket);
        try
        {
            await next();
        }
        finally
        {
            if (ReferenceEquals(features.Get<ICredentialSocketConnector>(), socket))
                features.Set<ICredentialSocketConnector>(null);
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
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers account binding and its own links of the account feature chain, for the
        /// user feature and for jobs that already have a grant.
        /// </summary>
        internal ITayOsBuilder AddAccountFeatures()
        {
            var services = tayOs.Builder.Services;
            tayOs.AddFeaturePolicy<IAccountFeatureContext, AccountGrantScopeFilter>();
            tayOs.AddFeatureProvider<IAccountFeatureContext, AccountGrantRequirements>();
            tayOs.AddFeatureProvider<IAccountFeatureContext, CredentialSocketLink>(CredentialSocketLink.Order);
            tayOs.AddFeatureProvider<IUserFeatureContext, UserAccountLink>();
            services.TryAddScoped<IConnectedAccountBinder, ConnectedAccountResolver>();
            return tayOs;
        }
    }
}

internal sealed class UserAccountGrants(ITayOsUser user, AccountConnections connections, IServiceProvider services)
    : IUserAccountGrants
{
    public async Task<Guid?> ReadRevisionAsync<TFeature>(string alias, CancellationToken ct) where TFeature : class
    {
        IConnectedAccount? account;
        Guid? revision;
        try
        {
            (account, _, revision) = await ResolveAsync(alias, null, ct);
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

    public async Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindAsync(string alias,
        Guid revision, CancellationToken ct)
    {
        var (account, status, _) = await ResolveAsync(alias, revision, ct);
        return (account, status);
    }

    internal async Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status, Guid? Revision)> ResolveAsync(
        string alias, Guid? expectedRevision, CancellationToken ct)
    {
        var changed = user.Changes.Watch(ChangeTopic.Account(alias));
        if (await connections.GetGrantAsync(alias, ct) is not { } grant || grant.ConnectionId != alias
            || grant.Revision == Guid.Empty)
        {
            return (null, AccountGrantBindingStatus.GrantMissing, null);
        }
        if (expectedRevision is { } revision && grant.Revision != revision)
        {
            return (null, AccountGrantBindingStatus.RevisionChanged, null);
        }

        if (grant.IsUnreadable)
            return (null, AccountGrantBindingStatus.ReconnectRequired, grant.Revision);

        var account = await services.GetRequiredService<IConnectedAccountBinder>().BindAsync(user, grant, changed, ct);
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
/// Routes account operations to the handed user's provider account stores.
/// </summary>
internal sealed class AccountConnections(ITayOsUser user, IEnumerable<AccountProviderDefinition> providers,
    IEnumerable<ILocalAccountSource>? local = null)
{
    public IProviderAccountStore GetStore(string provider) => user.AccountStore(provider);

    public ICredentialAccountStore GetCredentialStore(string provider) => user.CredentialAccountStore(provider);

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
            accounts.AddRange(await source.ReadAsync(user, null, ct));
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
            if ((await source.ReadAsync(user, alias, ct)).SingleOrDefault() is { } grant)
                return grant;
        }
        return null;
    }
}
