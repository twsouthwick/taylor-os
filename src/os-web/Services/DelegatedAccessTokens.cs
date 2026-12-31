using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Services;

/// <summary>
/// The delegated access token for one job attempt. It is refreshed before it expires and at most once after a rejection.
/// </summary>
internal sealed class DelegatedAccessTokens(IProviderAccountStore accounts, ConnectedAccountSettings settings,
    IDelegatedTokenRefresher tokenRefresher, TimeProvider time, AccountGrant grant, HttpClient client,
    Func<CancellationToken, Task>? checkProvider = null)
    : IAccessTokenSource
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RefreshDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PersistenceBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(30);
    private bool _retried;

    public bool CanRetryRejected => !_retried && !string.IsNullOrEmpty(grant.Tokens.RefreshToken);

    public async Task<string> GetAsync(CancellationToken ct)
    {
        if (checkProvider is not null)
            await checkProvider(ct);
        var observed = grant;
        return observed.Tokens.ExpiresAtUtc > time.GetUtcNow() + RefreshMargin
            ? observed.Tokens.AccessToken
            : await RenewAsync(observed, ct);
    }

    public async Task<string> RefreshAsync(CancellationToken ct)
    {
        var observed = grant;
        if (checkProvider is not null)
            await checkProvider(ct);
        _retried = true;
        return await RenewAsync(observed, ct);
    }

    private async Task<string> RenewAsync(AccountGrant observed, CancellationToken ct)
    {
        var registration = settings.Find(observed.Provider)?.Provider
            ?? throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        AccountGrant? attempted = null;
        try
        {
            await using var scope = await OpenRefreshScopeAsync(observed.ConnectionId, ct);
            if (scope is not null)
            {
                using var deadline = new CancellationTokenSource(RefreshDeadline - PersistenceBudget, time);
                using var refreshing = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
                try
                {
                    var current = CurrentGrant(await scope.ReadGrantAsync(refreshing.Token), observed, registration);
                    if (IsNewerUsableGrant(current, observed))
                        return Use(current);

                    attempted = current;
                    var refreshed = await tokenRefresher.RefreshAsync(client, registration, current.Tokens, time.GetUtcNow(), refreshing.Token);
                    var saved = await PersistAsync(scope, current, refreshed);
                    ct.ThrowIfCancellationRequested();
                    if (saved is not null)
                        return Use(saved);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // Check for a committed winner after releasing the lock.
                }
            }
        }
        catch (AccountProviderException error) when (attempted is not null && error.Failure == AccountProviderFailure.ReconnectRequired)
        {
            var current = CurrentGrant(await accounts.GetGrantAsync(observed.ConnectionId, ct), observed, registration);
            if (string.Equals(current.Tokens.RefreshToken, attempted.Tokens.RefreshToken, StringComparison.Ordinal))
                throw;
            if (current.Tokens.ExpiresAtUtc > time.GetUtcNow())
                return Use(current);
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }

        var winner = CurrentGrant(await accounts.GetGrantAsync(observed.ConnectionId, ct), observed, registration);
        return IsNewerUsableGrant(winner, attempted ?? observed)
            ? Use(winner)
            : throw new AccountProviderException(AccountProviderFailure.Transient);
    }

    private async Task<AccountGrant?> PersistAsync(IAccountTokenRefreshScope scope, AccountGrant current, DelegatedTokens refreshed)
    {
        // The provider may already have consumed the old token. Reserve time to save even if the caller cancels.
        using var deadline = new CancellationTokenSource(PersistenceBudget, time);
        try
        {
            return await scope.SaveAsync(current, refreshed, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<IAccountTokenRefreshScope?> OpenRefreshScopeAsync(string connectionId, CancellationToken ct)
    {
        using var wait = new CancellationTokenSource(LockWait, time);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, wait.Token);
        try
        {
            return await accounts.OpenTokenRefreshAsync(connectionId, waiting.Token);
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private bool IsNewerUsableGrant(AccountGrant current, AccountGrant previous) =>
        current.Tokens != previous.Tokens && current.Tokens.ExpiresAtUtc > time.GetUtcNow();

    private static AccountGrant CurrentGrant(AccountGrant? current, AccountGrant observed, AccountProviderRegistration registration)
    {
        if (current is null)
            throw new AccountProviderException(AccountProviderFailure.NotFound);
        if (current.ConnectionId != observed.ConnectionId || current.Provider != observed.Provider || current.Revision != observed.Revision)
            throw new AccountProviderException(AccountProviderFailure.ConnectionChanged);
        if (current.IsUnreadable || current.Credential is not null || current.ProviderAccountId != observed.ProviderAccountId
            || current.Tokens.ClientId != registration.ClientId)
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        return current;
    }

    private string Use(AccountGrant current)
    {
        grant = current;
        return current.Tokens.AccessToken;
    }
}

internal sealed class AccountBindingClients(ConnectedAccountSettings settings, IDelegatedTokenRefresher tokenRefresher,
    IHttpClientFactory http, CredentialAccountHttp credentials, TimeProvider time,
    CredentialAccessTokens credentialTokens) : IAccountBindingClients
{
    internal const string HttpClientName = "TaylorOS.InboxSync";

    public HttpClient CreateCredentialClient(Guid owner, AccountGrant grant, ServerAccountCredential credential,
        ICredentialAccountProvider? provider, Func<CancellationToken, Task> rejected, bool needsUpdate,
        Func<CancellationToken, Task> checkConnection)
    {
        var header = provider?.CredentialHeader;
        if (provider is not ICredentialAccountTokenSource source)
            return credentials.Create(credential, rejected, needsUpdate, checkConnection, header: header);

        var key = new CredentialAccessTokens.Key(owner, grant.Provider, grant.ConnectionId, grant.Revision);
        return credentials.Create(credential, token =>
        {
            credentialTokens.Remove(key);
            return rejected(token);
        }, needsUpdate, checkConnection, token => credentialTokens.GetAsync(key, source, credential, checkConnection, token),
            generation => credentialTokens.Remove(key, generation), header);
    }

    public ICredentialSocketConnector? CreateCredentialSocketConnector(AccountGrant grant, ServerAccountCredential credential,
        ICredentialAccountProvider? provider, Func<CancellationToken, Task> rejected, bool needsUpdate,
        Func<CancellationToken, Task> checkConnection) =>
        // A token source authenticates with an exchanged token, which the socket doesn't carry.
        provider is null or ICredentialAccountTokenSource ? null
            : credentials.CreateSocketConnector(credential, rejected, needsUpdate, checkConnection, provider.CredentialHeader);

    public (HttpClient Client, IAccessTokenSource Tokens, bool IsCurrentClient) CreateDelegatedClient(
        IProviderAccountStore store, AccountGrant grant, Func<CancellationToken, Task> checkConnection)
    {
        var client = http.CreateClient(HttpClientName);
        var tokens = new DelegatedAccessTokens(store, settings, tokenRefresher, time, grant, client, checkConnection);
        return (client, tokens, settings.Find(grant.Provider)?.Provider.ClientId == grant.Tokens.ClientId);
    }
}

internal static class AccountBindingClientsExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        internal ITayOsBuilder AddAccountBindingClients()
        {
            var services = tayOs.Builder.Services;
            services.TryAddSingleton<IDelegatedTokenRefresher, DelegatedTokenRefresher>();
            services.TryAddScoped<IAccountBindingClients, AccountBindingClients>();
            services.TryAddSingleton<CredentialAccountHttp>();
            services.TryAddSingleton<CredentialAccessTokens>();
            services.TryAddSingleton<CredentialConfirmations>();
            services.TryAddSingleton<CredentialPrivateNetwork>();
            services.TryAddSingleton<CredentialAccountConfirmation>();
            services.AddOptions<CredentialPrivateNetworkOptions>().BindConfiguration(CredentialPrivateNetwork.Section)
                .Validate(CredentialPrivateNetwork.IsValid, "Private account ranges must be inside an enabled private address family.")
                .ValidateOnStart();
            services.AddHttpClient(CredentialAccountHttp.ClientName)
                .ConfigurePrimaryHttpMessageHandler(CredentialAccountHttp.CreateTransport)
                .RemoveAllLoggers();
            services.AddHttpClient(AccountBindingClients.HttpClientName, client =>
                {
                    client.Timeout = TimeSpan.FromSeconds(30);
                    client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
                })
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
            return tayOs;
        }
    }
}
