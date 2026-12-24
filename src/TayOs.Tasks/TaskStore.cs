using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tasks;

internal sealed class TaskStore(IUserDbContextFactory contexts, IConnectedAccountState accounts, ICurrentUser currentUser)
{
    internal async Task<TayOsDbContextBase> OpenAsync(CancellationToken ct, bool locked = false)
    {
        var db = await contexts.CreateDbContextAsync(ct);
        try
        {
            if (db.CurrentOwnerId != currentUser.User.Id)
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

    internal IQueryable<ConnectedAccountState> ReadableAccounts(TayOsDbContextBase db) =>
        accounts.Query(db).Where(row => row.OwnerId == db.CurrentOwnerId &&
            (row.Access & ConnectedAccountAccess.TasksRead) != 0);

    internal Task<ConnectedAccountState?> AccountAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        ReadableAccounts(db).SingleOrDefaultAsync(row => row.Alias == alias, ct);

    internal static bool CanWrite(ConnectedAccountState? account, TaskSourceKey source) =>
        account is not null && account.Revision == source.Revision &&
        (account.Access & ConnectedAccountAccess.TasksWrite) != 0;

    internal static Task<TaskSourceRow?> SourceAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        db.Set<TaskSourceRow>().SingleOrDefaultAsync(row => row.AccountAlias == alias, ct);

    internal static async Task<TaskSourceRow> ResetGrantAsync(TayOsDbContextBase db, TaskSourceRow? row,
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

    internal static Task<int> DeleteListsAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        db.Set<TaskListRow>().Where(list => list.AccountAlias == alias).ExecuteDeleteAsync(ct);
}

internal sealed class TaskReconnectObserver : IAccountReconnectObserver
{
    public Task OnReconnectedAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        db.Set<TaskSourceRow>().Where(row => row.AccountAlias == alias).ExecuteDeleteAsync(ct);
}
