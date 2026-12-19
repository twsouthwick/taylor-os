namespace TayOs.Services;

/// <summary>
/// The delegated access token for one job attempt. It is refreshed before it expires and at most once after a rejection.
/// </summary>
internal sealed class DelegatedAccessTokens(IConnectedAccountStore accounts, ConnectedAccountSettings settings,
    IDelegatedTokenRefresher tokenRefresher, TimeProvider time, ILogger logger, Guid ownerId, MailboxGrant grant, HttpClient client)
    : IAccessTokenSource
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);
    private bool _retried;

    public bool CanRetryRejected => !_retried && !string.IsNullOrEmpty(grant.Tokens.RefreshToken);

    public async Task<string> GetAsync(CancellationToken ct) =>
        grant.Tokens.ExpiresAtUtc > time.GetUtcNow() + RefreshMargin ? grant.Tokens.AccessToken : await RenewAsync(ct);

    public Task<string> RefreshAsync(CancellationToken ct)
    {
        _retried = true;
        return RenewAsync(ct);
    }

    private async Task<string> RenewAsync(CancellationToken ct)
    {
        var registration = settings.Find(grant.Provider) ?? throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        var refreshed = await tokenRefresher.RefreshAsync(client, registration, grant.Tokens, time.GetUtcNow(), ct);
        var saved = await accounts.SaveRefreshedTokensAsync(ownerId, grant, refreshed, ct);
        if (saved is null)
        {
            // The connection changed; keep using the refreshed token for this attempt. Its writes are revision-fenced.
            logger.LogInformation("The connection changed while its tokens were refreshed; the newer grant was kept.");
        }
        grant = saved ?? grant with { Tokens = refreshed };
        return refreshed.AccessToken;
    }
}
