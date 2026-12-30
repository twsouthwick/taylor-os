using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tasks;

/// <summary>The PostgreSQL-backed <see cref="ITaskMutationStore"/>, bound to one opened owner.</summary>
internal sealed class TaskStore(ITayOsUser user, IConnectedAccountState accounts, IJobStateStore jobs, ILogger<TaskStore> logger)
    : ITaskMutationStore
{
    public async Task<IReadOnlyList<TaskAccount>> ReadAccountsAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var rows = await ReadableAccounts(accounts, db).AsNoTracking().ToListAsync(ct);
        return [.. rows.OrderBy(row => row.Alias, StringComparer.Ordinal).Select(row => new TaskAccount(row.Alias, row.DisplayName,
            row.Revision, row.Access.Contains(TasksAccountAccess.WriteId)))];
    }

    public async Task<TaskStoredSource?> ReadSourceAsync(string alias, Guid revision, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var current = ReadableAccounts(accounts, db);
        var row = await db.Set<TaskSourceRow>().AsNoTracking()
            .Where(row => row.AccountAlias == alias && row.Revision == revision &&
                current.Any(grant => grant.Alias == row.AccountAlias && grant.Revision == row.Revision))
            .Include(row => row.Lists).ThenInclude(list => list.Items).AsSingleQuery().SingleOrDefaultAsync(ct);
        if (row is null)
            return await current.AnyAsync(grant => grant.Alias == alias && grant.Revision == revision, ct)
                ? new(TaskSourceStatus.NotRefreshed, null, []) : null;
        return new(row.Status, row.LastGoodAt,
            [.. row.Lists.OrderBy(list => list.ListId, StringComparer.Ordinal).Select(list => list.ToSnapshot())]);
    }

    public async Task<TaskWriteTarget> ReadWriteTargetAsync(TaskSourceKey source, TaskListKey list, string? taskId,
        CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var canWrite = CanWrite(await AccountAsync(accounts, db, source.AccountAlias, ct), source);
        var row = await SourceAsync(db, source.AccountAlias, ct);
        var listExists = await db.Set<TaskListRow>().AnyAsync(row => row.AccountAlias == list.AccountAlias && row.ListId == list.ListId, ct);
        var item = taskId is null ? null : await db.Set<TaskItemRow>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.AccountAlias == list.AccountAlias && row.ListId == list.ListId && row.TaskId == taskId, ct);
        return new(canWrite, State(row), listExists, item?.ToItem());
    }

    public async Task<TaskWriteRequest?> ReadQueuedWriteAsync(Guid jobId, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var job = await jobs.Query(db).SingleOrDefaultAsync(job => job.Id == jobId && job.Kind == TaskJobKinds.Write, ct);
        return job is not null && jobs.TryReadInput(job, out var json) && json is not null
            ? JsonSerializer.Deserialize<SavedTaskWrite>(json)?.ToRequest() : null;
    }

    public async Task<TaskRefreshStart> BeginRefreshAsync(string alias, TaskJobFence fence, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct, locked: true);
        if (await AccountAsync(accounts, db, alias, ct) is not { } state)
            return new(TaskFenceResult.AccessLost, default, null);
        var row = await SourceAsync(db, alias, ct);
        if (row is { Status: TaskSourceStatus.OutcomeUnconfirmed } && row.Revision == state.Revision)
        {
            if (!await jobs.HoldsLeaseAsync(db, Lease(fence), lockForCommit: true, ct))
                return new(TaskFenceResult.LeaseLost, state.Revision, null);
            // The owner lock waits out any write already sending. Advance its marker so a write
            // that hasn't started sending can't run behind this read if its receipt later fails.
            row.Generation = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
        }
        await db.Database.CommitTransactionAsync(ct);
        return new(TaskFenceResult.Saved, state.Revision, State(row));
    }

    public async Task<TaskFenceResult> RecordRefreshAsync(TaskSourceKey source, Guid? generation, TaskRefreshRecord record,
        TaskJobFence fence, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct, locked: true);
        if (!await jobs.HoldsLeaseAsync(db, Lease(fence), lockForCommit: true, ct))
            return TaskFenceResult.LeaseLost;
        var row = await SourceAsync(db, source.AccountAlias, ct);
        if (await AccountAsync(accounts, db, source.AccountAlias, ct) is not { } current)
            return TaskFenceResult.AccessLost;
        if (current.Revision != source.Revision || row?.Generation != generation)
            return TaskFenceResult.SourceChanged;
        row = await ResetGrantAsync(db, row, source, ct);
        if (record.Lists is { } lists)
        {
            await DeleteListsAsync(db, source.AccountAlias, ct);
            db.Set<TaskListRow>().AddRange(lists.Select(list =>
            {
                var saved = new TaskListRow
                {
                    OwnerId = source.OwnerId, AccountAlias = source.AccountAlias, ListId = list.List.Key.ListId, Name = list.List.Name
                };
                saved.Items.AddRange(list.Items.Select(item => TaskItemRow.FromItem(source.OwnerId, item)));
                return saved;
            }));
            row.LastGoodAt = record.RefreshedAt;
        }
        row.Status = record.Status;
        row.Generation = Guid.NewGuid();
        await CommitAsync(db, ct);
        return TaskFenceResult.Saved;
    }

    public async Task<bool> MarkReconnectAsync(TaskSourceKey source, Guid? generation)
    {
        // A rejected grant must stop serving data even if the request or job was cancelled.
        var ct = CancellationToken.None;
        await using var db = await OpenAsync(ct, locked: true);
        var row = await SourceAsync(db, source.AccountAlias, ct);
        if (db.CurrentOwnerId != source.OwnerId || row?.Generation != generation ||
            (await AccountAsync(accounts, db, source.AccountAlias, ct))?.Revision != source.Revision)
            return false;
        row = await ResetGrantAsync(db, row, source, ct);
        row.Status = TaskSourceStatus.Reconnect;
        row.Generation = Guid.NewGuid();
        await CommitAsync(db, ct);
        return true;
    }

    public async Task<TaskFenceResult> CheckpointAsync(TaskSourceKey source, Guid generation, Guid attempt, TaskJobFence? fence,
        CancellationToken ct)
    {
        await using var db = await OpenAsync(ct, locked: true);
        if (!CanWrite(await AccountAsync(accounts, db, source.AccountAlias, ct), source))
            return TaskFenceResult.AccessLost;
        var row = await SourceAsync(db, source.AccountAlias, ct);
        if (row?.Generation != generation || row.Revision != source.Revision)
            return TaskFenceResult.SourceChanged;
        if (fence is { } checkedFence && !await jobs.HoldsLeaseAsync(db, Lease(checkedFence), lockForCommit: true, ct))
            return TaskFenceResult.LeaseLost;

        row.Status = TaskSourceStatus.OutcomeUnconfirmed;
        row.Generation = attempt;
        await CommitAsync(db, ct);
        return TaskFenceResult.Saved;
    }

    public async Task<ITaskWriteHold> HoldSendAsync(TaskSourceKey source, Guid attempt, CancellationToken ct)
    {
        var db = await OpenAsync(ct, locked: true);
        try
        {
            var row = await SourceAsync(db, source.AccountAlias, ct);
            var result = row?.Generation != attempt ? TaskFenceResult.SourceChanged
                : !CanWrite(await AccountAsync(accounts, db, source.AccountAlias, ct), source) ? TaskFenceResult.AccessLost
                : TaskFenceResult.Saved;
            return new WriteHold(db, row, source, result, jobs, logger);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public async Task<bool> ReplaceListAsync(TaskSourceKey source, TaskListKey list, IReadOnlyList<TaskItem> items, Guid receipt,
        CancellationToken ct)
    {
        try
        {
            await using var db = await OpenAsync(ct, locked: true);
            var row = await SourceAsync(db, source.AccountAlias, ct);
            if (row?.Generation != receipt || (await AccountAsync(accounts, db, source.AccountAlias, ct))?.Revision != source.Revision)
                return false;
            await Items(db, list).ExecuteDeleteAsync(ct);
            db.Set<TaskItemRow>().AddRange(items.Select(item => TaskItemRow.FromItem(source.OwnerId, item)));
            row.Status = TaskSourceStatus.Fresh;
            row.Generation = Guid.NewGuid();
            await CommitAsync(db, ct);
            return true;
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogWarning("Cannot save the affected task list ({FailureType}).", ex.GetType().Name);
            return false;
        }
    }

    private async Task<TayOsDbContextBase> OpenAsync(CancellationToken ct, bool locked = false)
    {
        var db = await user.Data.CreateDbContextAsync(ct);
        try
        {
            if (db.CurrentOwnerId != user.Id)
                throw new UnauthorizedAccessException("Tasks require the current owner's database scope.");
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

    private static TaskSourceState? State(TaskSourceRow? row) =>
        row is null ? null : new(row.Revision, row.Generation, row.Status, row.LastGoodAt);

    private static JobLease Lease(TaskJobFence fence) => new(fence.OwnerId, fence.JobId, fence.LeaseToken);

    private static async Task CommitAsync(TayOsDbContextBase db, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
    }

    internal static IQueryable<ConnectedAccountState> ReadableAccounts(IConnectedAccountState accounts, TayOsDbContextBase db) =>
        accounts.Query(db).Where(row => row.OwnerId == db.CurrentOwnerId &&
            ConnectedAccountState.HasAccess(row.AccessIds, TasksAccountAccess.ReadId));

    internal static Task<ConnectedAccountState?> AccountAsync(IConnectedAccountState accounts, TayOsDbContextBase db, string alias,
        CancellationToken ct) =>
        ReadableAccounts(accounts, db).SingleOrDefaultAsync(row => row.Alias == alias, ct);

    internal static bool CanWrite(ConnectedAccountState? account, TaskSourceKey source) =>
        account is not null && account.Revision == source.Revision &&
        account.Access.Contains(TasksAccountAccess.WriteId);

    private static Task<TaskSourceRow?> SourceAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        db.Set<TaskSourceRow>().SingleOrDefaultAsync(row => row.AccountAlias == alias, ct);

    private static async Task<TaskSourceRow> ResetGrantAsync(TayOsDbContextBase db, TaskSourceRow? row,
        TaskSourceKey source, CancellationToken ct)
    {
        if (row is null)
        {
            row = db.Set<TaskSourceRow>().Add(new TaskSourceRow
            {
                OwnerId = source.OwnerId,
                AccountAlias = source.AccountAlias,
                Revision = source.Revision
            }).Entity;
        }
        else if (row.Revision != source.Revision)
        {
            await DeleteListsAsync(db, row.AccountAlias, ct);
            row.Revision = source.Revision;
            row.LastGoodAt = null;
            row.Status = TaskSourceStatus.NotRefreshed;
        }
        return row;
    }

    private static Task<int> DeleteListsAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        db.Set<TaskListRow>().Where(list => list.AccountAlias == alias).ExecuteDeleteAsync(ct);

    private static IQueryable<TaskItemRow> Items(TayOsDbContextBase db, TaskListKey list) =>
        db.Set<TaskItemRow>().Where(item => item.AccountAlias == list.AccountAlias && item.ListId == list.ListId);

    private sealed class WriteHold(TayOsDbContextBase db, TaskSourceRow? row, TaskSourceKey source, TaskFenceResult result,
        IJobStateStore jobs, ILogger logger) : ITaskWriteHold
    {
        public TaskFenceResult Result => result;

        public Task<bool> HoldsLeaseAsync(TaskJobFence fence, CancellationToken ct) =>
            jobs.HoldsLeaseAsync(db, Lease(fence), lockForCommit: false, ct);

        public async Task<bool> SaveReceiptAsync(TaskWriteReceipt receipt, CancellationToken ct)
        {
            if (result == TaskFenceResult.SourceChanged || row is null)
                throw new InvalidOperationException("The write's marker changed, so it has no receipt to save.");
            row.Status = receipt.Status;
            row.Generation = receipt.Generation;
            try
            {
                if (receipt.Confirmed is { } confirmed)
                {
                    await Items(db, confirmed.Key.List).Where(item => item.TaskId == confirmed.Key.TaskId).ExecuteDeleteAsync(ct);
                    db.Set<TaskItemRow>().Add(TaskItemRow.FromItem(source.OwnerId, confirmed));
                }
                await CommitAsync(db, ct);
                return true;
            }
            catch (Exception ex) when (ex is DbException or DbUpdateException)
            {
                // The durable marker still prevents a retry if recording the provider's reply failed.
                logger.LogWarning("Tasks write receipt could not be saved ({FailureType}).", ex.GetType().Name);
                return false;
            }
        }

        public ValueTask DisposeAsync() => db.DisposeAsync();
    }
}

internal sealed class TaskReconnectObserver : IAccountReconnectObserver
{
    public Task OnReconnectedAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        db.Set<TaskSourceRow>().Where(row => row.AccountAlias == alias).ExecuteDeleteAsync(ct);
}
