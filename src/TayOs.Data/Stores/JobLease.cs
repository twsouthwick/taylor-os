using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal readonly record struct JobLease(Guid OwnerId, Guid JobId, Guid? Token);

internal enum JobLeaseState { Lost, Held, CancelRequested }

internal static class JobLeaseLock
{
    /// <summary>
    /// Locks this attempt's job row inside the caller's transaction, so the caller's writes commit only
    /// while this attempt still holds its lease. A newer attempt can't claim the job until they commit.
    /// </summary>
    internal static async Task<JobLeaseState> LockAsync(this JobLease lease, TayOsDbContext db, CancellationToken cancellationToken)
    {
        if (db.CurrentOwnerId != lease.OwnerId)
        {
            return JobLeaseState.Lost;
        }

        var rows = await db.Database.SqlQuery<bool>($"""
            SELECT "CancelRequested" AS "Value" FROM jobs
            WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId} AND "Status" = 'Running'
              AND "LeaseToken" = {lease.Token} AND "LeaseUntil" > clock_timestamp()
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        return rows.Count == 0 ? JobLeaseState.Lost : rows[0] ? JobLeaseState.CancelRequested : JobLeaseState.Held;
    }
}
