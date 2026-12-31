using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Home;

/// <summary>The database-backed <see cref="IHomeEntityStore"/>, bound to one opened owner.</summary>
internal sealed class HomeEntityStore(ITayOsUser user, IConnectedAccountState accounts, IJobStateStore jobs, TimeProvider clock)
    : IHomeEntityStore
{
    public async Task<IReadOnlyList<HomeAccount>> ReadAccountsAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var rows = await ReadableAccounts(accounts, db).AsNoTracking().ToListAsync(ct);
        return [.. rows.OrderBy(row => row.Alias, StringComparer.Ordinal).Select(row => new HomeAccount(row.Alias, row.DisplayName, row.Revision))];
    }

    public async Task<IReadOnlyList<HomeEntity>> ReadEntitiesAsync(string? alias, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var readable = ReadableAccounts(accounts, db).Select(account => account.Alias);
        var rows = await db.Set<HomeEntityRow>().AsNoTracking().Include(row => row.State)
            .Where(row => (alias == null || row.AccountAlias == alias) && readable.Contains(row.AccountAlias))
            .ToListAsync(ct);
        return [.. rows.OrderBy(row => row.AccountAlias, StringComparer.Ordinal).ThenBy(row => row.EntityId, StringComparer.Ordinal)
            .Select(ToEntity)];
    }

    public async Task<HomeAddResult> AddAsync(string alias, Guid revision, HomeEntityInfo entity, string? room, int limit,
        CancellationToken ct)
    {
        await using var db = await OpenAsync(ct, locked: true);
        if (await AccountAsync(accounts, db, alias, ct) is not { } account)
            return HomeAddResult.AccessLost;
        if (account.Revision != revision)
            return HomeAddResult.ConnectionChanged;
        var existing = db.Set<HomeEntityRow>().Where(row => row.AccountAlias == alias);
        if (await existing.AnyAsync(row => row.EntityId == entity.EntityId, ct))
            return HomeAddResult.AlreadyAdded;
        if (await existing.CountAsync(ct) >= limit)
            return HomeAddResult.LimitReached;
        db.Set<HomeEntityRow>().Add(new()
        {
            OwnerId = user.Id,
            AccountAlias = alias,
            EntityId = entity.EntityId,
            Name = entity.Name,
            Domain = entity.Domain,
            Room = room,
            Sensitivity = entity.Sensitivity,
            AddedAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
        return HomeAddResult.Added;
    }

    public async Task<bool> RemoveAsync(string alias, string entityId, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await db.Set<HomeEntityRow>().Where(row => row.AccountAlias == alias && row.EntityId == entityId)
            .ExecuteDeleteAsync(ct) > 0;
    }

    public async Task<bool> SetRoomAsync(string alias, string entityId, string? room, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var readable = ReadableAccounts(accounts, db).Select(account => account.Alias);
        return await db.Set<HomeEntityRow>()
            .Where(row => row.AccountAlias == alias && row.EntityId == entityId && readable.Contains(row.AccountAlias))
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Room, room), ct) > 0;
    }

    public async Task RequestAreaCheckAsync(string alias, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await db.Set<HomeEntityRow>().Where(row => row.AccountAlias == alias)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.AreaCheckedAt, (DateTimeOffset?)null), ct);
    }

    public async Task<HomeRecordResult> RecordStatesAsync(string alias, Guid revision, HomeJobFence fence,
        IReadOnlyList<HomeStateRecord> states, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct, locked: true);
        if (await CheckFenceAsync(db, alias, revision, fence, ct) is var result and not HomeRecordResult.Saved)
            return result;
        var byId = states.ToDictionary(state => state.EntityId, StringComparer.Ordinal);
        var rows = await db.Set<HomeEntityRow>().Include(row => row.State).Where(row => row.AccountAlias == alias).ToListAsync(ct);
        foreach (var row in rows)
        {
            if (!byId.TryGetValue(row.EntityId, out var record))
                continue;
            var state = row.State ??= new HomeStateRow { OwnerId = user.Id, AccountAlias = alias, EntityId = row.EntityId };
            state.Kind = record.Reading.Kind;
            state.Value = record.Reading.Value;
            state.Unit = record.Reading.Unit;
            state.LastChanged = record.Reading.LastChanged;
            state.ReadAt = record.ReadAt;
            state.Status = HomeSourceStatus.Fresh;
        }
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
        return HomeRecordResult.Saved;
    }

    public async Task<HomeRecordResult> MarkStatusAsync(string alias, Guid revision, HomeJobFence fence, HomeSourceStatus status,
        CancellationToken ct)
    {
        await using var db = await OpenAsync(ct, locked: true);
        if (await CheckFenceAsync(db, alias, revision, fence, ct) is var result and not HomeRecordResult.Saved)
            return result;
        await db.Set<HomeStateRow>().Where(row => row.AccountAlias == alias)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, status), ct);
        await db.Database.CommitTransactionAsync(ct);
        return HomeRecordResult.Saved;
    }

    // Runs under the owner lock, so a newer attempt or a reconnect can't commit between this check and the write.
    private async Task<HomeRecordResult> CheckFenceAsync(TayOsDbContextBase db, string alias, Guid revision, HomeJobFence fence,
        CancellationToken ct)
    {
        if (fence.OwnerId != user.Id
            || !await jobs.HoldsLeaseAsync(db, new(fence.OwnerId, fence.JobId, fence.LeaseToken), lockForCommit: true, ct))
            return HomeRecordResult.LeaseLost;
        return (await AccountAsync(accounts, db, alias, ct))?.Revision == revision
            ? HomeRecordResult.Saved
            : HomeRecordResult.SourceChanged;
    }

    public async Task<HomeRecordResult> RecordAreasAsync(string alias, Guid revision, HomeJobFence fence,
        IReadOnlyDictionary<string, string?>? areas, DateTimeOffset checkedAt, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct, locked: true);
        if (await CheckFenceAsync(db, alias, revision, fence, ct) is var result and not HomeRecordResult.Saved)
            return result;
        var rows = await db.Set<HomeEntityRow>().Where(row => row.AccountAlias == alias).ToListAsync(ct);
        foreach (var row in rows)
        {
            if (areas is null)
                row.AreaCheckedAt = checkedAt;
            else if (areas.TryGetValue(row.EntityId, out var area))
                (row.Area, row.AreaCheckedAt) = (area, checkedAt);
        }
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
        return HomeRecordResult.Saved;
    }

    private static HomeEntity ToEntity(HomeEntityRow row) => new(row.AccountAlias, row.EntityId, row.Name, row.Domain, row.Room,
        row.Sensitivity, row.State is { } state
            ? new(state.Kind, state.Value, state.Unit, state.LastChanged, state.ReadAt, state.Status)
            : null, row.Area, row.AreaCheckedAt);

    private async Task<TayOsDbContextBase> OpenAsync(CancellationToken ct, bool locked = false)
    {
        var db = await user.Data.CreateDbContextAsync(ct);
        try
        {
            if (db.CurrentOwnerId != user.Id)
                throw new UnauthorizedAccessException("Home requires the current owner's database scope.");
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

    private static IQueryable<ConnectedAccountState> ReadableAccounts(IConnectedAccountState accounts, TayOsDbContextBase db) =>
        accounts.Query(db).Where(row => row.OwnerId == db.CurrentOwnerId &&
            ConnectedAccountState.HasAccess(row.AccessIds, HomeAccountAccess.ReadId));

    private static Task<ConnectedAccountState?> AccountAsync(IConnectedAccountState accounts, TayOsDbContextBase db, string alias,
        CancellationToken ct) =>
        ReadableAccounts(accounts, db).SingleOrDefaultAsync(row => row.Alias == alias, ct);
}
