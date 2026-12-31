using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Photos;

/// <summary>The database-backed <see cref="IPhotoMemoryStore"/>, bound to one opened owner.</summary>
internal sealed class PhotoMemoryStore(ITayOsUser user, IConnectedAccountState accounts, IJobStateStore jobs) : IPhotoMemoryStore
{
    public async Task<IReadOnlyList<PhotoMemoryAccount>> ReadAccountsAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var rows = await ReadableAccounts(accounts, db).AsNoTracking().ToListAsync(ct);
        return [.. rows.OrderBy(row => row.Alias, StringComparer.Ordinal).Select(row => new PhotoMemoryAccount(row.Alias, row.Revision, row.CacheGeneration))];
    }

    public async Task<IReadOnlyList<PhotoMemorySource>> ReadSourcesAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var readable = ReadableAccounts(accounts, db);
        // A source synced under an earlier grant isn't shown: the account was reconnected since.
        var rows = await db.Set<PhotoMemorySourceRow>().AsNoTracking().Include(row => row.Photos)
            .Where(row => readable.Any(account => account.Alias == row.AccountAlias && account.Revision == row.Revision))
            .ToListAsync(ct);
        return [.. rows.OrderBy(row => row.AccountAlias, StringComparer.Ordinal).Select(ToSource)];
    }

    public async Task<PhotoRecordResult> RecordMemoriesAsync(string alias, Guid revision, PhotoJobFence fence, DateOnly date,
        DateTimeOffset syncedAt, IReadOnlyList<PhotoMemory> memories, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct, locked: true);
        if (await CheckFenceAsync(db, alias, revision, fence, ct) is var result and not PhotoRecordResult.Saved)
            return result;

        await db.Set<PhotoMemoryRow>().Where(row => row.AccountAlias == alias).ExecuteDeleteAsync(ct);
        var source = await db.Set<PhotoMemorySourceRow>().SingleOrDefaultAsync(row => row.AccountAlias == alias, ct);
        if (source is null)
            db.Set<PhotoMemorySourceRow>().Add(source = new() { OwnerId = user.Id, AccountAlias = alias });
        (source.Revision, source.AttemptedFor, source.AttemptedAt, source.SyncedFor, source.SyncedAt, source.Status) =
            (revision, date, syncedAt, date, syncedAt, PhotoMemoryStatus.Fresh);
        db.Set<PhotoMemoryRow>().AddRange(memories.SelectMany(memory => memory.Photos.Select((photo, position) => new PhotoMemoryRow
        {
            OwnerId = user.Id,
            AccountAlias = alias,
            Year = memory.Year,
            Position = position,
            PhotoKey = photo.Key,
            Placeholder = photo.Placeholder
        })));
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
        return PhotoRecordResult.Saved;
    }

    public async Task<PhotoRecordResult> MarkStatusAsync(string alias, Guid revision, PhotoJobFence fence, DateOnly date,
        DateTimeOffset attemptedAt, PhotoMemoryStatus status, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct, locked: true);
        if (await CheckFenceAsync(db, alias, revision, fence, ct) is var result and not PhotoRecordResult.Saved)
            return result;
        var source = await db.Set<PhotoMemorySourceRow>().SingleOrDefaultAsync(row => row.AccountAlias == alias, ct);
        if (source is null)
            db.Set<PhotoMemorySourceRow>().Add(source = new() { OwnerId = user.Id, AccountAlias = alias, Revision = revision });
        else if (source.Revision != revision)
        {
            // Memories read through an earlier grant are never kept for a new one.
            await db.Set<PhotoMemoryRow>().Where(row => row.AccountAlias == alias).ExecuteDeleteAsync(ct);
            (source.Revision, source.SyncedFor, source.SyncedAt) = (revision, null, null);
        }
        (source.AttemptedFor, source.AttemptedAt, source.Status) = (date, attemptedAt, status);
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
        return PhotoRecordResult.Saved;
    }

    // Runs under the owner lock, so a newer attempt or a reconnect can't commit between this check and the write.
    private async Task<PhotoRecordResult> CheckFenceAsync(TayOsDbContextBase db, string alias, Guid revision, PhotoJobFence fence,
        CancellationToken ct)
    {
        if (fence.OwnerId != user.Id
            || !await jobs.HoldsLeaseAsync(db, new(fence.OwnerId, fence.JobId, fence.LeaseToken), lockForCommit: true, ct))
            return PhotoRecordResult.LeaseLost;
        return (await ReadableAccounts(accounts, db).SingleOrDefaultAsync(row => row.Alias == alias, ct))?.Revision == revision
            ? PhotoRecordResult.Saved
            : PhotoRecordResult.SourceChanged;
    }

    private static PhotoMemorySource ToSource(PhotoMemorySourceRow row) => new(row.AccountAlias, row.AttemptedFor, row.AttemptedAt, row.SyncedFor,
        row.SyncedAt, row.Status,
        [.. row.Photos.GroupBy(photo => photo.Year).OrderByDescending(year => year.Key).Select(year => new PhotoMemory(year.Key,
            [.. year.OrderBy(photo => photo.Position).Select(photo => new MemoryPhoto(photo.PhotoKey, photo.Placeholder))]))]);

    private async Task<TayOsDbContextBase> OpenAsync(CancellationToken ct, bool locked = false)
    {
        var db = await user.Data.CreateDbContextAsync(ct);
        try
        {
            if (db.CurrentOwnerId != user.Id)
                throw new UnauthorizedAccessException("Photos requires the current owner's database scope.");
            if (locked)
            {
                await db.Database.BeginTransactionAsync(ct);
                await db.LockOwnerAsync(ct);
            }
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    internal static IQueryable<ConnectedAccountState> ReadableAccounts(IConnectedAccountState accounts, TayOsDbContextBase db) =>
        accounts.Query(db).Where(row => row.OwnerId == db.CurrentOwnerId &&
            ConnectedAccountState.HasAccess(row.AccessIds, PhotosAccountAccess.ReadId));
}
