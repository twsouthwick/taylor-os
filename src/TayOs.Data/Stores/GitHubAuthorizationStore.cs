using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

/// <summary>The GitHub account a user authorized. <paramref name="Id"/> is GitHub's immutable numeric user ID.</summary>
internal sealed record GitHubAccount(long Id, string Login);

/// <summary>A GitHub App user-to-server grant. Never logged or put in job payloads.</summary>
internal sealed record GitHubUserTokens(string AccessToken, DateTimeOffset AccessTokenExpiresAtUtc, string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAtUtc, string ClientId)
{
    public override string ToString() => nameof(GitHubUserTokens);
}

/// <summary>What the Accounts pane may show about an owner's GitHub authorization. It contains no tokens.</summary>
internal sealed record GitHubAuthorizationStatus(string Login, bool ReconnectRequired);

internal sealed record GitHubGrant(GitHubAccount Account, Guid Revision, GitHubUserTokens Tokens, byte[] ProtectedTokens,
    bool ReconnectRequired)
{
    public override string ToString() => $"{nameof(GitHubGrant)} {{ {Account.Login} }}";
}

internal interface IGitHubAuthorizationStore
{
    Task<GitHubAuthorizationStatus?> GetStatusAsync(Guid ownerId, CancellationToken ct);
    Task<GitHubGrant?> GetGrantAsync(Guid ownerId, CancellationToken ct);
    Task<string> SaveAsync(Guid ownerId, GitHubAccount account, GitHubUserTokens tokens, CancellationToken ct);
    Task<GitHubGrant?> SaveRefreshedTokensAsync(Guid ownerId, GitHubGrant grant, GitHubUserTokens tokens, CancellationToken ct);
    Task<T> WithRefreshLockAsync<T>(Guid ownerId, Func<CancellationToken, Task<T>> refresh, CancellationToken ct);
    Task MarkReconnectRequiredAsync(Guid ownerId, Guid revision, CancellationToken ct);
    Task<bool> RemoveAsync(Guid ownerId, CancellationToken ct);
}

/// <summary>
/// Owner-scoped storage for each user's own GitHub authorization for Copilot (#56). Tokens are protected with a
/// purpose bound to the owner and GitHub user, so a row copied to another owner or account can't be read.
/// </summary>
internal sealed class GitHubAuthorizationStore(
    OwnerScopedDbContextFactory contexts, IDataProtectionProvider protection, TimeProvider time) : IGitHubAuthorizationStore
{
    internal const string Purpose = "TaylorOS.GitHubAuthorizationTokens.v1";

    public async Task<GitHubAuthorizationStatus?> GetStatusAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.GitHubAuthorizations.AsNoTracking()
            .Select(a => new GitHubAuthorizationStatus(a.Login, a.ReconnectRequiredAtUtc != null))
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>Reads the owner's grant, or null when it is missing or can't be decrypted for this owner.</summary>
    public async Task<GitHubGrant?> GetGrantAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var record = await db.GitHubAuthorizations.AsNoTracking().SingleOrDefaultAsync(ct);
        if (record is null || Unprotect(protection, ownerId, record.GitHubUserId, record.ProtectedTokens) is not { } tokens)
        {
            return null;
        }

        return new GitHubGrant(new GitHubAccount(record.GitHubUserId, record.Login), record.Revision, tokens,
            record.ProtectedTokens, record.ReconnectRequiredAtUtc is not null);
    }

    /// <summary>Saves a grant the owner just authorized, replacing any earlier one. Returns "connected" or "reconnected".</summary>
    public async Task<string> SaveAsync(Guid ownerId, GitHubAccount account, GitHubUserTokens tokens, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var record = await db.GitHubAuthorizations.SingleOrDefaultAsync(ct);
        var ciphertext = Protect(protection, ownerId, account.Id, tokens);
        if (record is null)
        {
            db.GitHubAuthorizations.Add(new GitHubAuthorizationRecord
            {
                OwnerId = ownerId, GitHubUserId = account.Id, Login = account.Login, Revision = Guid.NewGuid(),
                ProtectedTokens = ciphertext, ConnectedAtUtc = time.GetUtcNow()
            });
        }
        else
        {
            record.GitHubUserId = account.Id;
            record.Login = account.Login;
            record.Revision = Guid.NewGuid();
            record.ProtectedTokens = ciphertext;
            record.ConnectedAtUtc = time.GetUtcNow();
            record.ReconnectRequiredAtUtc = null;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return record is null ? "connected" : "reconnected";
    }

    /// <summary>
    /// Saves rotated tokens only if the grant is unchanged, so a concurrent reconnect or refresh wins. The revision
    /// rotates with the tokens, so a rejection recorded against the old tokens can't flag the new ones. Returns the
    /// grant to use next, or null when another writer changed it first.
    /// </summary>
    public async Task<GitHubGrant?> SaveRefreshedTokensAsync(Guid ownerId, GitHubGrant grant, GitHubUserTokens tokens, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var ciphertext = Protect(protection, ownerId, grant.Account.Id, tokens);
        var previous = grant.ProtectedTokens;
        var revision = Guid.NewGuid();
        var saved = await db.GitHubAuthorizations
            .Where(a => a.Revision == grant.Revision && a.GitHubUserId == grant.Account.Id && a.ProtectedTokens == previous)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProtectedTokens, ciphertext).SetProperty(a => a.Revision, revision), ct) == 1;
        return saved ? grant with { Revision = revision, Tokens = tokens, ProtectedTokens = ciphertext } : null;
    }

    /// <summary>
    /// Runs <paramref name="refresh"/> while holding an owner-scoped PostgreSQL lock, so only one replica at a time
    /// reads, exchanges and saves the owner's single-use refresh token. The lock isn't the owner row lock, so other
    /// owner writes aren't blocked by the call to GitHub.
    /// </summary>
    public async Task<T> WithRefreshLockAsync<T>(Guid ownerId, Func<CancellationToken, Task<T>> refresh, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var key = $"taylor-os:github-refresh:{ownerId:N}";
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
        var result = await refresh(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    /// <summary>Records that this grant was rejected, so the owner is asked to reconnect. A newer grant is kept as is.</summary>
    public async Task MarkReconnectRequiredAsync(Guid ownerId, Guid revision, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var now = time.GetUtcNow();
        await db.GitHubAuthorizations.Where(a => a.Revision == revision && a.ReconnectRequiredAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ReconnectRequiredAtUtc, now), ct);
    }

    public async Task<bool> RemoveAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.GitHubAuthorizations.ExecuteDeleteAsync(ct) > 0;
    }

    internal static IDataProtector Protector(IDataProtectionProvider protection, Guid ownerId, long gitHubUserId) =>
        protection.CreateProtector(Purpose, ownerId.ToString("N"),
            gitHubUserId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static byte[] Protect(IDataProtectionProvider protection, Guid ownerId, long gitHubUserId, GitHubUserTokens tokens) =>
        Protector(protection, ownerId, gitHubUserId).Protect(JsonSerializer.SerializeToUtf8Bytes(tokens));

    internal static GitHubUserTokens? Unprotect(IDataProtectionProvider protection, Guid ownerId, long gitHubUserId, byte[] ciphertext)
    {
        try
        {
            return JsonSerializer.Deserialize<GitHubUserTokens>(Protector(protection, ownerId, gitHubUserId).Unprotect(ciphertext));
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return null;
        }
    }
}
