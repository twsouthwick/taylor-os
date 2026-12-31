using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Services;

/// <summary>
/// The delegated access token for one job attempt. It is refreshed before it expires and at most once after a rejection.
/// </summary>
internal sealed class DelegatedAccessTokens(IProviderAccountStore accounts, ConnectedAccountSettings settings,
    IDelegatedTokenRefresher tokenRefresher, TimeProvider time, ILogger logger, AccountGrant grant, HttpClient client,
    Func<CancellationToken, Task>? checkProvider = null)
    : IAccessTokenSource
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);
    private bool _retried;

    public bool CanRetryRejected => !_retried && !string.IsNullOrEmpty(grant.Tokens.RefreshToken);

    public async Task<string> GetAsync(CancellationToken ct)
    {
        if (checkProvider is not null)
            await checkProvider(ct);
        return grant.Tokens.ExpiresAtUtc > time.GetUtcNow() + RefreshMargin ? grant.Tokens.AccessToken : await RenewAsync(ct);
    }

    public async Task<string> RefreshAsync(CancellationToken ct)
    {
        if (checkProvider is not null)
            await checkProvider(ct);
        _retried = true;
        return await RenewAsync(ct);
    }

    private async Task<string> RenewAsync(CancellationToken ct)
    {
        var registration = settings.Find(grant.Provider) ?? throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        var refreshed = await tokenRefresher.RefreshAsync(client, registration.Provider, grant.Tokens, time.GetUtcNow(), ct);
        var saved = await accounts.SaveRefreshedTokensAsync(grant, refreshed, ct);
        if (saved is null)
        {
            // A different attempt may have saved tokens, or the connection may have changed.
            if (checkProvider is not null)
                await checkProvider(ct);
            logger.LogInformation("The stored tokens changed during refresh; the newer stored tokens were kept.");
        }
        grant = saved ?? grant with { Tokens = refreshed };
        return refreshed.AccessToken;
    }
}

internal sealed class AccountBindingClients(ConnectedAccountSettings settings, IDelegatedTokenRefresher tokenRefresher,
    IHttpClientFactory http, CredentialAccountHttp credentials, TimeProvider time, ILogger<ConnectedAccountResolver> logger,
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
        var tokens = new DelegatedAccessTokens(store, settings, tokenRefresher, time, logger, grant, client, checkConnection);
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
