using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

internal sealed class AccountSyncState : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string ConnectionAlias { get; init; }
    public JobKind Kind { get; init; }
    public Guid GrantRevision { get; set; }
    public DateTimeOffset? NotBeforeUtc { get; set; }
    public string? ProtectedCursor { get; set; }
}

internal sealed class AccountSyncStore(IConnectedAccountState accounts, IDataProtectionProvider protection, TimeProvider time)
{
    internal static IQueryable<AccountSyncState> Paused(TayOsDbContextBase db, DateTimeOffset now) =>
        db.Set<AccountSyncState>().Where(state => state.NotBeforeUtc > now);

    public async Task<bool> IsPausedAsync(ITayOsUser user, string alias, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await Paused(db, time.GetUtcNow()).AnyAsync(state => state.ConnectionAlias == alias, ct);
    }

    public async Task<IAccountSyncRun> OpenAsync(ITayOsUser user, JobInfo job, Guid revision, CancellationToken ct)
    {
        var alias = RequireAlias(job);
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var sealedCursor = await db.Set<AccountSyncState>()
            .Where(state => state.ConnectionAlias == alias && state.Kind == job.Kind && state.GrantRevision == revision)
            .Select(state => state.ProtectedCursor).SingleOrDefaultAsync(ct);
        return new Run(this, user, job, revision,
            sealedCursor is null ? null : Protector(job, revision).Unprotect(sealedCursor));
    }

    private async Task SaveAsync(ITayOsUser user, JobInfo job, Guid revision, AccountSyncHints? hints, string? cursor,
        CancellationToken ct)
    {
        var alias = RequireAlias(job);
        var now = time.GetUtcNow();
        var deadline = hints?.NotBeforeUtc is { } notBefore && notBefore > now ? notBefore.ToUniversalTime() : (DateTimeOffset?)null;
        if (hints?.Budget is { } budget && budget.Remaining < budget.Reserve && budget.ResetsAtUtc > now
            && (deadline is null || budget.ResetsAtUtc > deadline))
        {
            deadline = budget.ResetsAtUtc;
        }
        if (deadline is null && cursor is null)
            return;

        await using var scope = await LockedJobContext.OpenAsync(user.Data, ct);
        var db = scope.Db;
        if (await db.JobOperations.LockLeaseAsync(db, job.Lease, ct) != JobLeaseState.Held)
            throw new OperationCanceledException("The account sync lost its job lease.", ct);
        if (!await accounts.Query(db).AnyAsync(account => account.Alias == alias && account.Revision == revision, ct))
            throw new JobFailedException("account_sync_grant_changed", "The account connection changed. Queue a new sync.");

        var state = await db.Set<AccountSyncState>()
            .SingleOrDefaultAsync(state => state.ConnectionAlias == alias && state.Kind == job.Kind, ct);
        if (state is null)
        {
            state = new() { OwnerId = user.Id, ConnectionAlias = alias, Kind = job.Kind, GrantRevision = revision };
            db.Add(state);
        }
        else if (state.GrantRevision != revision)
        {
            state.GrantRevision = revision;
            state.NotBeforeUtc = null;
            state.ProtectedCursor = null;
        }

        if (deadline is { } pause && (state.NotBeforeUtc is null || pause > state.NotBeforeUtc))
            state.NotBeforeUtc = pause;
        if (cursor is not null)
            state.ProtectedCursor = Protector(job, revision).Protect(cursor);
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
    }

    private IDataProtector Protector(JobInfo job, Guid revision) => protection.CreateProtector(
        "TaylorOS.AccountSyncCursor.v1", job.Lease.OwnerId.ToString("N"), RequireAlias(job), job.Kind.Name, revision.ToString("N"));

    private static string RequireAlias(JobInfo job) =>
        job.ConnectionAlias ?? throw new InvalidOperationException("Account sync requires a connection.");

    private sealed class Run(AccountSyncStore store, ITayOsUser user, JobInfo job, Guid revision, string? cursor) : IAccountSyncRun
    {
        [JsonIgnore]
        public string? Cursor { get; } = cursor;

        public Task ReportHintsAsync(AccountSyncHints hints, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(hints);
            return store.SaveAsync(user, job, revision, hints, null, ct);
        }

        public Task AdvanceCursorAsync(string cursor, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(cursor);
            return store.SaveAsync(user, job, revision, null, cursor, ct);
        }
    }
}
