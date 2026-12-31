using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tasks;

/// <summary>
/// Deletes saved lists and tasks from an account that no longer resolves or that were refreshed before its maximum cache
/// age. The source then reads as not refreshed until the next refresh, unless it already needs attention.
/// </summary>
internal sealed class TaskRetention(IOwnerChangePublisher changes) : IAccountDataRetention
{
    public IQueryable<Guid> Owners(TayOsDbContextBase db) => db.Set<TaskSourceRow>().IgnoreQueryFilters()
        .Where(row => row.LastGoodAt != null).Select(row => row.OwnerId);

    public async Task PurgeAsync(ITayOsUser user, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        var purged = new List<string>();
        foreach (var source in await db.Set<TaskSourceRow>().Where(row => row.LastGoodAt != null).ToListAsync(ct))
        {
            if (await user.ReadCacheCutoffAsync(source.AccountAlias, now, ct) is not { } cutoff || source.LastGoodAt >= cutoff)
                continue;
            await db.Set<TaskListRow>().Where(list => list.AccountAlias == source.AccountAlias).ExecuteDeleteAsync(ct);
            source.LastGoodAt = null;
            // Pending mutations and list-refresh receipts were fenced on the deleted lists.
            source.Generation = Guid.NewGuid();
            if (source.Status is TaskSourceStatus.Fresh or TaskSourceStatus.Stale or TaskSourceStatus.OutcomeUnconfirmed)
                source.Status = TaskSourceStatus.NotRefreshed;
            purged.Add(source.AccountAlias);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        foreach (var alias in purged)
            changes.Publish(user.Id, TaskChangeTopics.Sources(alias));
    }
}
