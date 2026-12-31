using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

public sealed record ReconnectTarget(string Id, Guid Revision)
{
    public bool CredentialRejected { get; init; }
}

/// <summary>The outcome of saving a grant, and the saved grant's revision when one was saved.</summary>
public sealed record ConnectedAccountSave(string Outcome, Guid? Revision = null)
{
    public string? Alias { get; init; }
}

public interface IProviderAccountStore
{
    /// <summary>Loads the current owner's grants, including metadata for unreadable sign-ins, in one query.</summary>
    Task<AccountGrant[]> LoadAllAsync(CancellationToken ct);
    Task<ReconnectTarget?> GetReconnectTargetAsync(string id, CancellationToken ct);
    Task<ConnectedAccountSave> SaveGrantAsync(ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct,
        ConnectedAccountAccess access);
    Task<bool> RemoveAsync(string id, CancellationToken ct);
    Task BumpCacheGenerationAsync(string connectionId, CancellationToken ct);
    Task<CacheScope?> GetCacheScopeAsync(string connectionId, CancellationToken ct);
    Task<AccountGrant?> GetGrantAsync(string connectionId, CancellationToken ct);
    Task<AccountGrant?> SaveRefreshedTokensAsync(AccountGrant grant, DelegatedTokens tokens, CancellationToken ct);

    /// <summary>Opens an exclusive refresh scope for this owner's connection. Dispose it to release the lock.</summary>
    Task<IAccountTokenRefreshScope> OpenTokenRefreshAsync(string connectionId, CancellationToken ct) =>
        throw new NotSupportedException("This account store does not provide token refresh scopes.");
}

public interface IAccountTokenRefreshScope : IAsyncDisposable
{
    Task<AccountGrant?> ReadGrantAsync(CancellationToken ct);

    /// <summary>Conditionally saves the refreshed tokens, completing the scope's transaction.</summary>
    Task<AccountGrant?> SaveAsync(AccountGrant grant, DelegatedTokens tokens, CancellationToken ct);
}

public interface ICredentialAccountStore
{
    Task<ConnectedAccountSave> SaveCredentialAsync(ReconnectTarget? target, ProviderAccount profile,
        ServerAccountCredential credential, ConnectedAccountAccess access, CancellationToken ct);
    Task MarkCredentialRejectedAsync(string alias, Guid revision, CancellationToken ct);
}

/// <summary>
/// One user's grants for one provider. The platform's user link creates it for the user it is handed, so it reads that
/// user's owner and data rather than an ambient current user; read it with <c>user.AccountStore(provider)</c>.
/// </summary>
public sealed class ProviderAccountStore<TRow>(string provider,
    ITayOsUser user, IDataProtectionProvider protection, TimeProvider time,
    IOwnerChangePublisher changes, IJobLifecycleStore jobLifecycle, ILogger<ProviderAccountStore<TRow>> logger,
    IEnumerable<JobRegistration> jobs, IEnumerable<IAccountReconnectObserver> reconnectObservers,
    IEnumerable<IAccountRemovalObserver> removalObservers, IOptions<ConnectedAccountScopeOptions> scopes,
    IEnumerable<IAccountDisconnectObserver> disconnectObservers) : IProviderAccountStore, ICredentialAccountStore
    where TRow : ProviderAccountRow, new()
{
    internal UnreadableAccountWarnings ReadWarnings { private get; set; } = new();

    public async Task<AccountGrant[]> LoadAllAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var rows = await db.Set<TRow>().AsNoTracking().Include(a => a.Connection)
            .OrderBy(a => a.Connection.DisplayName).ThenBy(a => a.Alias).ToArrayAsync(ct);
        return rows.Select(ReadGrant).ToArray();
    }

    public async Task<ReconnectTarget?> GetReconnectTargetAsync(string id, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var accounts = db.Set<TRow>().Where(a => a.Alias == id);
        return await (typeof(CredentialAccountRow).IsAssignableFrom(typeof(TRow))
            ? accounts.Select(a => new ReconnectTarget(a.Alias, a.Revision)
            {
                CredentialRejected = EF.Property<bool>(a, nameof(CredentialAccountRow.CredentialRejected))
            })
            : accounts.Select(a => new ReconnectTarget(a.Alias, a.Revision))).SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// Saves a new or renewed grant. <paramref name="access"/> records what the grant allows, replacing what an
    /// earlier grant allowed. A reconnect drops the connection's jobs as their registrations ask and lets each
    /// <see cref="IAccountReconnectObserver"/> reset its own state in the same transaction.
    /// </summary>
    public Task<ConnectedAccountSave> SaveGrantAsync(ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct,
        ConnectedAccountAccess access) =>
        SaveAsync(target, profile, tokens, access, TokenPurpose, static (row, ciphertext) => row.ProtectedTokens = ciphertext, ct);

    public Task<ConnectedAccountSave> SaveCredentialAsync(ReconnectTarget? target, ProviderAccount profile,
        ServerAccountCredential credential, ConnectedAccountAccess access, CancellationToken ct) =>
        SaveAsync(target, profile, credential, access, CredentialPurpose, static (row, ciphertext) =>
        {
            var credentialRow = (CredentialAccountRow)(ProviderAccountRow)row;
            credentialRow.ProtectedCredential = ciphertext;
            credentialRow.CredentialRejected = false;
        }, ct);

    private async Task<ConnectedAccountSave> SaveAsync<T>(ReconnectTarget? target, ProviderAccount profile, T secret,
        ConnectedAccountAccess access, string purpose, Action<TRow, byte[]> saveSecret, CancellationToken ct)
    {
        var ownerId = user.Id;
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);

        if (secret is ServerAccountCredential credential)
        {
            if (!await user.Providers.IsEnabledAsync(provider, ct))
                return new("provider-disabled");
            if (credential.ExpiresAtUtc <= time.GetUtcNow())
                return new("credential-invalid");
        }

        var accounts = db.Set<TRow>().Include(a => a.Connection);
        var account = target is null
            ? await accounts.SingleOrDefaultAsync(a => a.ProviderAccountId == profile.Id, ct)
            : await accounts.SingleOrDefaultAsync(a => a.Alias == target.Id, ct);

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

        var ciphertext = Protector(purpose, ownerId, profile.Id).Protect(JsonSerializer.SerializeToUtf8Bytes(secret));
        var connectionId = account?.Alias ?? Guid.NewGuid().ToString("N");
        var revision = Guid.NewGuid();
        access = scopes.Value.IncludingReads(access);
        if (account is null)
        {
            account = new TRow
            {
                OwnerId = ownerId, ProviderAccountId = profile.Id, Alias = connectionId,
                Revision = revision, Access = access,
                Connection = new AccountConnection
                {
                    OwnerId = ownerId, Provider = provider, Alias = connectionId, DisplayName = profile.DisplayName,
                    CreatedAtUtc = time.GetUtcNow()
                }
            };
            saveSecret(account, ciphertext);
            db.Set<TRow>().Add(account);
        }
        else
        {
            account.Revision = revision;
            saveSecret(account, ciphertext);
            account.Access = access;
            await ConnectedAccountCacheGeneration.BumpAsync(db, account.Alias, ct);
            account.Connection.DisplayName = profile.DisplayName;

            // Confirmation and retry share this owner lock with the job queue. Work that must not outlive the old grant
            // is dropped; a running job stops before its next write because the grant revision changed.
            await jobLifecycle.OnAccountReconnectedAsync(db, account.Alias, jobs, ct);

            foreach (var observer in reconnectObservers)
            {
                await observer.OnReconnectedAsync(db, account.Alias, ct);
            }
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        changes.Publish(ownerId, ChangeTopic.Account(connectionId));
        return new(target is null ? "connected" : "reconnected", revision) { Alias = connectionId };
    }

    public async Task<bool> RemoveAsync(string id, CancellationToken ct)
    {
        var ownerId = user.Id;
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        var account = await db.Set<TRow>().Include(a => a.Connection).SingleOrDefaultAsync(a => a.Alias == id, ct);
        if (account is null)
        {
            return false;
        }

        // The generation outlives the connection, so entries cached for it stay unreachable.
        await ConnectedAccountCacheGeneration.BumpAsync(db, account.Alias, ct);
        // The connection's own rows cascade; observers drop state that may hold its data without a foreign key to it.
        foreach (var observer in removalObservers)
        {
            await observer.OnRemovingAsync(db, account.Alias, ct);
        }
        db.Set<AccountConnection>().Remove(account.Connection);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        changes.Publish(ownerId, ChangeTopic.Account(account.Alias));

        // The removal is committed, so a failing purge is logged and left to the hourly retention sweep.
        foreach (var observer in disconnectObservers)
        {
            try
            {
                await observer.OnDisconnectedAsync(user, account.Alias, ct);
            }
            catch (Exception exception)
            {
                logger.LogWarning("Could not purge a removed account's data ({FailureType}). The retention sweep will.",
                    exception.GetType().Name);
                if (ct.IsCancellationRequested)
                    break;
            }
        }
        return true;
    }

    private const string TokenPurpose = "TaylorOS.ConnectedAccountTokens.v1";
    private const string CredentialPurpose = "TaylorOS.ConnectedAccountCredential.v1";

    private IDataProtector Protector(string purpose, Guid ownerId, string providerAccountId) =>
        protection.CreateProtector(purpose, ownerId.ToString("N"), provider, providerAccountId);

    public async Task MarkCredentialRejectedAsync(string alias, Guid revision, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        var row = await db.Set<TRow>().SingleOrDefaultAsync(a => a.Alias == alias && a.Revision == revision, ct);
        if (row is not CredentialAccountRow { CredentialRejected: false } credentialRow)
        {
            return;
        }
        credentialRow.CredentialRejected = true;
        await ConnectedAccountCacheGeneration.BumpAsync(db, alias, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        changes.Publish(user.Id, ChangeTopic.Account(alias));
    }

    /// <summary>
    /// The shared-cache scope for one owner's connection at its current generation, or null when the
    /// connection no longer exists (disconnected), so nothing can be cached for it.
    /// </summary>
    public async Task<CacheScope?> GetCacheScopeAsync(string connectionId, CancellationToken ct)
    {
        var ownerId = user.Id;
        await using var db = await user.Data.CreateDbContextAsync(ct);
        if (!await db.Set<TRow>().AnyAsync(a => a.Alias == connectionId, ct))
        {
            return null;
        }
        var generation = await db.Set<ConnectionCacheGeneration>().Where(g => g.ConnectionId == connectionId)
            .Select(g => (long?)g.Generation).SingleOrDefaultAsync(ct);
        return CacheScope.Connection(ownerId, connectionId, generation ?? 0);
    }

    /// <summary>Makes the connection's cached entries unreachable, for example after its credentials were revoked.</summary>
    public async Task BumpCacheGenerationAsync(string connectionId, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        await ConnectedAccountCacheGeneration.BumpAsync(db, connectionId, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Reads the grant for one owner's connection, or null when the connection is missing.</summary>
    public async Task<AccountGrant?> GetGrantAsync(string connectionId, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await GetGrantAsync(db, connectionId, ct);
    }

    private async Task<AccountGrant?> GetGrantAsync(TayOsDbContextBase db, string connectionId, CancellationToken ct)
    {
        var account = await db.Set<TRow>().AsNoTracking().Include(a => a.Connection)
            .SingleOrDefaultAsync(a => a.Alias == connectionId, ct);
        return account is null ? null : ReadGrant(account);
    }

    public async Task<IAccountTokenRefreshScope> OpenTokenRefreshAsync(string connectionId, CancellationToken ct)
    {
        var db = await user.Data.CreateDbContextAsync(ct);
        try
        {
            await db.Database.BeginTransactionAsync(ct);
            await db.LockTokenRefreshAsync(connectionId, ct);
            ct.ThrowIfCancellationRequested();
            return new TokenRefreshScope(this, db, connectionId);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private sealed class TokenRefreshScope(ProviderAccountStore<TRow> store, TayOsDbContextBase db, string connectionId)
        : IAccountTokenRefreshScope
    {
        public Task<AccountGrant?> ReadGrantAsync(CancellationToken ct) => store.GetGrantAsync(db, connectionId, ct);

        public async Task<AccountGrant?> SaveAsync(AccountGrant grant, DelegatedTokens tokens, CancellationToken ct)
        {
            if (grant.ConnectionId != connectionId)
                throw new ArgumentException("The grant must belong to this refresh scope.", nameof(grant));

            var saved = await store.SaveRefreshedTokensAsync(db, grant, tokens, ct);
            await db.Database.CommitTransactionAsync(ct);
            return saved;
        }

        public ValueTask DisposeAsync() => db.DisposeAsync();
    }

    private AccountGrant ReadGrant(TRow account)
    {
        try
        {
            if (account is CredentialAccountRow credentialRow)
            {
                var credential = JsonSerializer.Deserialize<ServerAccountCredential>(
                    Protector(CredentialPurpose, user.Id, account.ProviderAccountId).Unprotect(credentialRow.ProtectedCredential))
                    ?? throw new JsonException("The stored grant has no credential.");
                return new AccountGrant(account.Alias, provider, account.ProviderAccountId, account.Revision, account.Access,
                    account.Connection.DisplayName, credential, credentialRow.CredentialRejected)
                    { ProviderRow = account };
            }
            var tokens = JsonSerializer.Deserialize<DelegatedTokens>(
                Protector(TokenPurpose, user.Id, account.ProviderAccountId).Unprotect(account.ProtectedTokens))
                ?? throw new JsonException("The stored grant has no tokens.");
            return new AccountGrant(account.Alias, provider, account.ProviderAccountId, account.Revision, tokens,
                account.ProtectedTokens, account.Access, account.Connection.DisplayName)
                { ProviderRow = account };
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
        {
            if (ReadWarnings.FirstFailure(user.Id, account.Alias, account.Revision))
                logger.LogWarning("The saved sign-in for account {AccountId} could not be read.", account.Alias);
            return AccountGrant.Unreadable(account.Alias, provider, account.Revision, account.Access, account.Connection.DisplayName);
        }
    }

    /// <summary>
    /// Saves refreshed tokens only if the grant is unchanged, so a concurrent reconnect wins. The revision
    /// is kept so an in-progress reconnect is not invalidated by a background refresh. Returns the grant
    /// to use for the next refresh, or null when the connection changed and the newer grant was kept.
    /// </summary>
    public async Task<AccountGrant?> SaveRefreshedTokensAsync(AccountGrant grant, DelegatedTokens tokens, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var saved = await SaveRefreshedTokensAsync(db, grant, tokens, ct);
        await transaction.CommitAsync(ct);
        return saved;
    }

    private async Task<AccountGrant?> SaveRefreshedTokensAsync(
        TayOsDbContextBase db, AccountGrant grant, DelegatedTokens tokens, CancellationToken ct)
    {
        if (grant.Provider != provider || grant.IsUnreadable)
        {
            throw new ArgumentException("The grant must be readable and belong to this provider.", nameof(grant));
        }
        var ownerId = user.Id;
        await db.LockOwnerAsync(ct);
        var ciphertext = Protector(TokenPurpose, ownerId, grant.ProviderAccountId).Protect(JsonSerializer.SerializeToUtf8Bytes(tokens));
        var previous = grant.ProtectedTokens;
        var saved = await db.Set<TRow>()
            .Where(a => a.Alias == grant.ConnectionId && a.ProviderAccountId == grant.ProviderAccountId &&
                a.Revision == grant.Revision && a.ProtectedTokens == previous)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProtectedTokens, ciphertext), ct) == 1;
        return saved ? grant with { Tokens = tokens, ProtectedTokens = ciphertext } : null;
    }
}

internal sealed class UnreadableAccountWarnings
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Owner, string Alias, Guid Revision), byte> _failed = new();

    public bool FirstFailure(Guid owner, string alias, Guid revision) => _failed.TryAdd((owner, alias, revision), 0);
}

public static class ConnectedAccountCacheGeneration
{
    // An atomic upsert in the caller's transaction, so concurrent bumps never lose an increment.
    public static Task<int> BumpAsync(TayOsDbContextBase db, string connectionId, CancellationToken ct)
    {
        if (db.CurrentOwnerId is not { } ownerId || db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An owner-scoped transaction is required.");
        }
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO connection_cache_generations ("OwnerId", "ConnectionId", "Generation")
            VALUES ({ownerId}, {connectionId}, 1)
            ON CONFLICT ("OwnerId", "ConnectionId")
            DO UPDATE SET "Generation" = connection_cache_generations."Generation" + 1
            """, ct);
    }
}
