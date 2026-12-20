using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record ConnectedAccountInfo(string Id, string Provider, string DisplayName,
    ConnectedAccountAccess Access = ConnectedAccountAccess.MailRead);

internal sealed record ReconnectTarget(string Id, Guid Revision);

/// <summary>The outcome of saving a grant, and the saved grant's revision when one was saved.</summary>
internal sealed record ConnectedAccountSave(string Outcome, Guid? Revision = null);

internal interface IConnectedAccountStore
{
    Task<ConnectedAccountInfo[]> ListAsync(CancellationToken ct);
    Task<ReconnectTarget?> GetReconnectTargetAsync(string provider, string id, CancellationToken ct);
    Task<string> SaveAsync(string provider, ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct,
        ConnectedAccountAccess access = ConnectedAccountAccess.MailRead);
    Task<ConnectedAccountSave> SaveGrantAsync(string provider, ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct,
        ConnectedAccountAccess access = ConnectedAccountAccess.MailRead);
    Task<string?> RemoveAsync(string id, CancellationToken ct);
    Task BumpCacheGenerationAsync(string connectionId, CancellationToken ct);
    Task<CacheScope?> GetCacheScopeAsync(string connectionId, CancellationToken ct);
    Task<AccountGrant?> GetGrantAsync(string connectionId, CancellationToken ct);
    Task<AccountGrant?> SaveRefreshedTokensAsync(AccountGrant grant, DelegatedTokens tokens, CancellationToken ct);
}

internal sealed class ConnectedAccountStore(
    IUserDbContextFactory contexts, ICurrentUser currentUser, IDataProtectionProvider protection, TimeProvider time, IOwnerChangePublisher changes,
    IEnumerable<JobRegistration>? jobs = null, IEnumerable<IAccountReconnectObserver>? reconnectObservers = null) : IConnectedAccountStore
{
    public async Task<ConnectedAccountInfo[]> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        return await db.ConnectedAccounts.AsNoTracking().OrderBy(a => a.Provider).ThenBy(a => a.Mailbox.DisplayName)
            .ThenBy(a => a.ConnectionId)
            .Select(a => new ConnectedAccountInfo(a.ConnectionId, a.Provider, a.Mailbox.DisplayName!, a.Access))
            .ToArrayAsync(ct);
    }

    public async Task<ReconnectTarget?> GetReconnectTargetAsync(string provider, string id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        return await db.ConnectedAccounts.Where(a => a.Provider == provider && a.ConnectionId == id)
            .Select(a => new ReconnectTarget(a.ConnectionId, a.Revision)).SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// Saves a new or renewed grant. <paramref name="access"/> records what the grant allows, replacing what an
    /// earlier grant allowed. A reconnect drops the connection's jobs as their registrations ask and lets each
    /// <see cref="IAccountReconnectObserver"/> reset its own state in the same transaction.
    /// </summary>
    public async Task<string> SaveAsync(string provider, ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct,
        ConnectedAccountAccess access = ConnectedAccountAccess.MailRead) =>
        (await SaveGrantAsync(provider, target, profile, tokens, ct, access)).Outcome;

    /// <inheritdoc cref="SaveAsync"/>
    public async Task<ConnectedAccountSave> SaveGrantAsync(string provider, ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct,
        ConnectedAccountAccess access = ConnectedAccountAccess.MailRead)
    {
        var ownerId = currentUser.User.Id;
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);

        var accounts = db.ConnectedAccounts.Include(a => a.Mailbox);
        var account = target is null
            ? await accounts.SingleOrDefaultAsync(a => a.Provider == provider && a.ProviderAccountId == profile.Id, ct)
            : await accounts.SingleOrDefaultAsync(a => a.Provider == provider && a.ConnectionId == target.Id, ct);

        if (target is null && account is not null)
        {
            return new("already-connected");
        }
        if (target is not null && (account is null || account.Revision != target.Revision))
        {
            return new("connection-changed");
        }
        if (account is not null && !string.Equals(account.ProviderAccountId, profile.Id, StringComparison.Ordinal))
        {
            return new("account-mismatch");
        }

        var ciphertext = TokenProtector(ownerId, provider, profile.Id).Protect(JsonSerializer.SerializeToUtf8Bytes(tokens));
        var connectionId = account?.ConnectionId ?? Guid.NewGuid().ToString("N");
        var revision = Guid.NewGuid();
        if (account is null)
        {
            account = new ConnectedAccount
            {
                OwnerId = ownerId, Provider = provider, ProviderAccountId = profile.Id, ConnectionId = connectionId,
                Revision = revision, ProtectedTokens = ciphertext, Access = access.IncludingReads(),
                Mailbox = new AccountConnection
                {
                    OwnerId = ownerId, Provider = provider, Alias = connectionId, DisplayName = profile.DisplayName,
                    CreatedAtUtc = time.GetUtcNow()
                }
            };
            db.ConnectedAccounts.Add(account);
        }
        else
        {
            account.Revision = revision;
            account.ProtectedTokens = ciphertext;
            account.Access = access.IncludingReads();
            await BumpCacheGenerationAsync(db, ownerId, account.ConnectionId, ct);
            account.Mailbox.DisplayName = profile.DisplayName;

            // Confirmation and retry share this owner lock with the job queue. Work that must not outlive the old grant
            // is dropped; a running job stops before its next write because the grant revision changed.
            jobs ??= [];
            var deleteAll = jobs.Where(j => j.Reconnect == JobReconnect.DeleteAll).Select(j => j.Kind).Distinct().ToArray();
            var deleteQueued = jobs.Where(j => j.Reconnect == JobReconnect.DeleteQueued).Select(j => j.Kind).Distinct().ToArray();
            if (deleteAll.Length + deleteQueued.Length > 0)
            {
                await db.Jobs.Where(j => j.ConnectionAlias == account.ConnectionId && (deleteAll.Contains(j.Kind)
                    || (deleteQueued.Contains(j.Kind) && j.Status == WorkItemStatus.Queued))).ExecuteDeleteAsync(ct);
            }

            foreach (var observer in reconnectObservers ?? [])
            {
                await observer.OnReconnectedAsync(db, account.ConnectionId, ct);
            }

            // The old grant's Reconnect outcomes no longer apply, so scheduled syncs and Today's agenda refresh resume.
            await db.Jobs.Where(j => j.ConnectionAlias == account.ConnectionId && j.Status == WorkItemStatus.Reconnect)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, WorkItemStatus.Failed)
                    .SetProperty(x => x.Message, "Reconnected. Waiting for the next sync."), ct);
        }

        // Older code must not interpret a replaced grant using stale legacy settings.
        db.Entry(account).Property<int>("Capabilities").CurrentValue = 0;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        changes.Publish(ownerId, ChangeTopic.Account(connectionId));
        return new(target is null ? "connected" : "reconnected", revision);
    }

    public async Task<string?> RemoveAsync(string id, CancellationToken ct)
    {
        var ownerId = currentUser.User.Id;
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var account = await db.ConnectedAccounts.Include(a => a.Mailbox).SingleOrDefaultAsync(a => a.ConnectionId == id, ct);
        if (account is null)
        {
            return null;
        }

        // The generation outlives the connection, so entries cached for it stay unreachable.
        await BumpCacheGenerationAsync(db, ownerId, account.ConnectionId, ct);
        // The connection's own jobs and their Copilot sessions cascade; cross-connection sessions may hold its mail too.
        await CopilotSessionStore.DeleteCrossConnectionAsync(db, ct);
        db.AccountConnections.Remove(account.Mailbox);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        changes.Publish(ownerId, ChangeTopic.Account(account.ConnectionId));
        return account.Provider;
    }

    internal IDataProtector TokenProtector(Guid ownerId, string provider, string providerAccountId) =>
        TokenProtector(protection, ownerId, provider, providerAccountId);

    internal static IDataProtector TokenProtector(IDataProtectionProvider protection, Guid ownerId, string provider, string providerAccountId) =>
        protection.CreateProtector("TaylorOS.ConnectedAccountTokens.v1", ownerId.ToString("N"), provider, providerAccountId);

    /// <summary>
    /// The shared-cache scope for one owner's connection at its current generation, or null when the
    /// connection no longer exists (disconnected), so nothing can be cached for it.
    /// </summary>
    public async Task<CacheScope?> GetCacheScopeAsync(string connectionId, CancellationToken ct)
    {
        var ownerId = currentUser.User.Id;
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        if (!await db.ConnectedAccounts.AnyAsync(a => a.ConnectionId == connectionId, ct))
        {
            return null;
        }
        var generation = await db.ConnectionCacheGenerations.Where(g => g.ConnectionId == connectionId)
            .Select(g => (long?)g.Generation).SingleOrDefaultAsync(ct);
        return CacheScope.Connection(ownerId, connectionId, generation ?? 0);
    }

    /// <summary>Makes the connection's cached entries unreachable, for example after its credentials were revoked.</summary>
    public async Task BumpCacheGenerationAsync(string connectionId, CancellationToken ct)
    {
        var ownerId = currentUser.User.Id;
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        await BumpCacheGenerationAsync(db, ownerId, connectionId, ct);
        await transaction.CommitAsync(ct);
    }

    // An atomic upsert, so concurrent bumps never lose an increment. It joins the caller's transaction, if any.
    internal static Task<int> BumpCacheGenerationAsync(TayOsDbContextBase db, Guid ownerId, string connectionId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO connection_cache_generations ("OwnerId", "ConnectionId", "Generation")
            VALUES ({ownerId}, {connectionId}, 1)
            ON CONFLICT ("OwnerId", "ConnectionId")
            DO UPDATE SET "Generation" = connection_cache_generations."Generation" + 1
            """, ct);

    /// <summary>Reads the delegated grant for one owner's connection, or null when it is missing or unreadable.</summary>
    public async Task<AccountGrant?> GetGrantAsync(string connectionId, CancellationToken ct)
    {
        var ownerId = currentUser.User.Id;
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var account = await db.ConnectedAccounts.AsNoTracking().Include(a => a.Mailbox)
            .SingleOrDefaultAsync(a => a.ConnectionId == connectionId, ct);
        if (account is null)
        {
            return null;
        }

        try
        {
            var tokens = JsonSerializer.Deserialize<DelegatedTokens>(
                TokenProtector(ownerId, account.Provider, account.ProviderAccountId).Unprotect(account.ProtectedTokens));
            return tokens is null ? null
                : new AccountGrant(account.ConnectionId, account.Provider, account.ProviderAccountId, account.Revision, tokens,
                    account.ProtectedTokens, account.Access, account.Mailbox.DisplayName);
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
    public async Task<AccountGrant?> SaveRefreshedTokensAsync(AccountGrant grant, DelegatedTokens tokens, CancellationToken ct)
    {
        var ownerId = currentUser.User.Id;
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var ciphertext = TokenProtector(ownerId, grant.Provider, grant.ProviderAccountId).Protect(JsonSerializer.SerializeToUtf8Bytes(tokens));
        var previous = grant.ProtectedTokens;
        var saved = await db.ConnectedAccounts
            .Where(a => a.ConnectionId == grant.ConnectionId && a.Revision == grant.Revision && a.ProtectedTokens == previous)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProtectedTokens, ciphertext), ct) == 1;
        await transaction.CommitAsync(ct);
        return saved ? grant with { Tokens = tokens, ProtectedTokens = ciphertext } : null;
    }
}
