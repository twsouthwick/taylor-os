using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record ConnectedAccountInfo(string Id, string Provider, string DisplayName);
internal sealed record ReconnectTarget(string Id, Guid Revision);
internal sealed record DelegatedTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAtUtc, string ClientId)
{
    public override string ToString() => nameof(DelegatedTokens);
}
internal sealed record ProviderAccount(string Id, string DisplayName);

internal interface IConnectedAccountStore
{
    Task<ConnectedAccountInfo[]> ListAsync(Guid ownerId, CancellationToken ct);
    Task<ReconnectTarget?> GetReconnectTargetAsync(Guid ownerId, string provider, string id, CancellationToken ct);
    Task<string> SaveAsync(Guid ownerId, string provider, ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct);
    Task<string?> RemoveAsync(Guid ownerId, string id, CancellationToken ct);
    Task BumpCacheGenerationAsync(Guid ownerId, string connectionId, CancellationToken ct);
    Task<MailboxGrant?> GetGrantAsync(Guid ownerId, string connectionId, CancellationToken ct);
    Task<MailboxGrant?> SaveRefreshedTokensAsync(Guid ownerId, MailboxGrant grant, DelegatedTokens tokens, CancellationToken ct);
}

internal sealed class ConnectedAccountStore(
    OwnerScopedDbContextFactory contexts, IDataProtectionProvider protection, TimeProvider time, JobSignals signals) : IConnectedAccountStore
{
    public async Task<ConnectedAccountInfo[]> ListAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.ConnectedAccounts.AsNoTracking().OrderBy(a => a.Provider).ThenBy(a => a.Mailbox.DisplayName)
            .ThenBy(a => a.ConnectionId)
            .Select(a => new ConnectedAccountInfo(a.ConnectionId, a.Provider, a.Mailbox.DisplayName!))
            .ToArrayAsync(ct);
    }

    public async Task<ReconnectTarget?> GetReconnectTargetAsync(Guid ownerId, string provider, string id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.ConnectedAccounts.Where(a => a.Provider == provider && a.ConnectionId == id)
            .Select(a => new ReconnectTarget(a.ConnectionId, a.Revision)).SingleOrDefaultAsync(ct);
    }

    public async Task<string> SaveAsync(Guid ownerId, string provider, ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);

        var accounts = db.ConnectedAccounts.Include(a => a.Mailbox);
        var account = target is null
            ? await accounts.SingleOrDefaultAsync(a => a.Provider == provider && a.ProviderAccountId == profile.Id, ct)
            : await accounts.SingleOrDefaultAsync(a => a.Provider == provider && a.ConnectionId == target.Id, ct);

        if (target is null && account is not null)
        {
            return "already-connected";
        }
        if (target is not null && (account is null || account.Revision != target.Revision))
        {
            return "connection-changed";
        }
        if (account is not null && !string.Equals(account.ProviderAccountId, profile.Id, StringComparison.Ordinal))
        {
            return "account-mismatch";
        }

        var ciphertext = TokenProtector(ownerId, provider, profile.Id).Protect(JsonSerializer.SerializeToUtf8Bytes(tokens));
        if (account is null)
        {
            var connectionId = Guid.NewGuid().ToString("N");
            db.ConnectedAccounts.Add(new ConnectedAccount
            {
                OwnerId = ownerId, Provider = provider, ProviderAccountId = profile.Id, ConnectionId = connectionId,
                Revision = Guid.NewGuid(), ProtectedTokens = ciphertext,
                Mailbox = new MailboxAccount
                {
                    OwnerId = ownerId, Provider = provider, Alias = connectionId, DisplayName = profile.DisplayName,
                    CreatedAtUtc = time.GetUtcNow()
                }
            });
        }
        else
        {
            account.Revision = Guid.NewGuid();
            account.ProtectedTokens = ciphertext;
            await BumpCacheGenerationAsync(db, ownerId, account.ConnectionId, ct);
            account.Mailbox.DisplayName = profile.DisplayName;

            // Confirmation and retry share this owner lock with the job queue. Old previews
            // (including in-flight previews) and their synthetic apply jobs cannot be reused.
            await db.Jobs.Where(j => j.ConnectionAlias == account.ConnectionId
                && (j.Kind == JobKind.BuildCleanupPreview || j.Kind == JobKind.ApplyCleanupPlan)).ExecuteDeleteAsync(ct);
            await db.PreparedMailboxOperations.Where(o => o.MailboxAlias == account.ConnectionId
                && o.Status == PreparedOperationStatus.Prepared).ExecuteDeleteAsync(ct);
            // Let scheduled Inbox sync resume; the last good snapshot and cursor stay.
            await db.InboxSyncStates.Where(s => s.MailboxAlias == account.ConnectionId && s.Status == InboxSyncStatus.Reconnect)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, InboxSyncStatus.Failed)
                    .SetProperty(x => x.LastError, "Reconnected. Waiting for the next sync."), ct);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (target is not null)
        {
            signals.Publish(ownerId, wakeWorker: false);
        }
        return target is null ? "connected" : "reconnected";
    }

    public async Task<string?> RemoveAsync(Guid ownerId, string id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var account = await db.ConnectedAccounts.Include(a => a.Mailbox).SingleOrDefaultAsync(a => a.ConnectionId == id, ct);
        if (account is null)
        {
            return null;
        }

        // The generation outlives the connection, so entries cached for it stay unreachable.
        await BumpCacheGenerationAsync(db, ownerId, account.ConnectionId, ct);
        db.MailboxAccounts.Remove(account.Mailbox);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        signals.Publish(ownerId, wakeWorker: false);
        return account.Provider;
    }

    internal IDataProtector TokenProtector(Guid ownerId, string provider, string providerAccountId) =>
        protection.CreateProtector("TaylorOS.ConnectedAccountTokens.v1", ownerId.ToString("N"), provider, providerAccountId);

    /// <summary>
    /// The shared-cache scope for one owner's connection at its current generation, or null when the
    /// connection no longer exists (disconnected), so nothing can be cached for it.
    /// </summary>
    public async Task<CacheScope?> GetCacheScopeAsync(Guid ownerId, string connectionId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        if (!await db.ConnectedAccounts.AnyAsync(a => a.ConnectionId == connectionId, ct))
        {
            return null;
        }
        var generation = await db.ConnectionCacheGenerations.Where(g => g.ConnectionId == connectionId)
            .Select(g => (long?)g.Generation).SingleOrDefaultAsync(ct);
        return CacheScope.Connection(ownerId, connectionId, generation ?? 0);
    }

    /// <summary>Makes the connection's cached entries unreachable, for example after its credentials were revoked.</summary>
    public async Task BumpCacheGenerationAsync(Guid ownerId, string connectionId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await BumpCacheGenerationAsync(db, ownerId, connectionId, ct);
    }

    // An atomic upsert, so concurrent bumps never lose an increment. It joins the caller's transaction, if any.
    private static Task<int> BumpCacheGenerationAsync(TayOsDbContext db, Guid ownerId, string connectionId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO connection_cache_generations ("OwnerId", "ConnectionId", "Generation")
            VALUES ({ownerId}, {connectionId}, 1)
            ON CONFLICT ("OwnerId", "ConnectionId")
            DO UPDATE SET "Generation" = connection_cache_generations."Generation" + 1
            """, ct);

    /// <summary>Reads the delegated grant for one owner's connection, or null when it is missing or unreadable.</summary>
    public async Task<MailboxGrant?> GetGrantAsync(Guid ownerId, string connectionId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var account = await db.ConnectedAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.ConnectionId == connectionId, ct);
        if (account is null)
        {
            return null;
        }

        try
        {
            var tokens = JsonSerializer.Deserialize<DelegatedTokens>(
                TokenProtector(ownerId, account.Provider, account.ProviderAccountId).Unprotect(account.ProtectedTokens));
            return tokens is null ? null
                : new MailboxGrant(account.ConnectionId, account.Provider, account.ProviderAccountId, account.Revision, tokens, account.ProtectedTokens);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves refreshed tokens only if the grant is unchanged, so a concurrent reconnect wins. The revision
    /// is kept so an in-progress reconnect is not invalidated by a background refresh. Returns the grant
    /// to use for the next refresh, or null when the connection changed and the newer grant was kept.
    /// </summary>
    public async Task<MailboxGrant?> SaveRefreshedTokensAsync(Guid ownerId, MailboxGrant grant, DelegatedTokens tokens, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var ciphertext = TokenProtector(ownerId, grant.Provider, grant.ProviderAccountId).Protect(JsonSerializer.SerializeToUtf8Bytes(tokens));
        var previous = grant.ProtectedTokens;
        var saved = await db.ConnectedAccounts
            .Where(a => a.ConnectionId == grant.ConnectionId && a.Revision == grant.Revision && a.ProtectedTokens == previous)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProtectedTokens, ciphertext), ct) == 1;
        await transaction.CommitAsync(ct);
        return saved ? grant with { Tokens = tokens, ProtectedTokens = ciphertext } : null;
    }
}

internal sealed record MailboxGrant(
    string ConnectionId, string Provider, string ProviderAccountId, Guid Revision, DelegatedTokens Tokens, byte[] ProtectedTokens)
{
    public override string ToString() => $"{nameof(MailboxGrant)} {{ {Provider} }}";
}

internal static class DelegatedTokenRefresher
{
    public static async Task<DelegatedTokens> RefreshAsync(HttpClient client, ConnectedAccountRegistration registration,
        DelegatedTokens tokens, DateTimeOffset now, CancellationToken ct)
    {
        if (!string.Equals(tokens.ClientId, registration.ClientId, StringComparison.Ordinal))
        {
            // The operator changed the app registration; the old refresh token cannot be used with it.
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, registration.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = registration.ClientId,
                ["client_secret"] = registration.ClientSecret,
                ["refresh_token"] = tokens.RefreshToken
            })
        };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, ct);
        OAuthEmailProvider.ThrowIfUnavailable(response);
        if (!response.IsSuccessStatusCode)
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = json.RootElement;
        var access = OAuthEmailProvider.ReadString(root, "access_token");
        var seconds = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("expires_in", out var expires)
            ? expires.ValueKind == JsonValueKind.Number && expires.TryGetInt32(out var n) ? n
                : int.TryParse(expires.ValueKind == JsonValueKind.String ? expires.GetString() : null,
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 0
            : 0;
        if (string.IsNullOrWhiteSpace(access) || access.Any(c => c is <= ' ' or > '~') || seconds <= 0
            || !string.Equals(OAuthEmailProvider.ReadString(root, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        var refresh = OAuthEmailProvider.ReadString(root, "refresh_token");
        return tokens with
        {
            AccessToken = access,
            RefreshToken = string.IsNullOrWhiteSpace(refresh) ? tokens.RefreshToken : refresh,
            ExpiresAtUtc = now.AddSeconds(seconds)
        };
    }
}
