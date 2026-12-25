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
            // The connection changed; keep using the refreshed token for this attempt. Its writes are revision-fenced.
            logger.LogInformation("The connection changed while its tokens were refreshed; the newer grant was kept.");
        }
        grant = saved ?? grant with { Tokens = refreshed };
        return refreshed.AccessToken;
    }
}
