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

internal sealed class ConnectedAccountStore(
    OwnerScopedDbContextFactory contexts, IDataProtectionProvider protection, TimeProvider time, JobSignals signals)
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
            account.Mailbox.DisplayName = profile.DisplayName;

            // Confirmation and retry share this owner lock with the job queue. Old previews
            // (including in-flight previews) and their synthetic apply jobs cannot be reused.
            await db.Jobs.Where(j => j.ConnectionAlias == account.ConnectionId
                && (j.Kind == JobKind.BuildCleanupPreview || j.Kind == JobKind.ApplyCleanupPlan)).ExecuteDeleteAsync(ct);
            await db.PreparedMailboxOperations.Where(o => o.MailboxAlias == account.ConnectionId
                && o.Status == PreparedOperationStatus.Prepared).ExecuteDeleteAsync(ct);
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

        db.MailboxAccounts.Remove(account.Mailbox);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        signals.Publish(ownerId, wakeWorker: false);
        return account.Provider;
    }

    internal IDataProtector TokenProtector(Guid ownerId, string provider, string providerAccountId) =>
        protection.CreateProtector("TaylorOS.ConnectedAccountTokens.v1", ownerId.ToString("N"), provider, providerAccountId);
}
