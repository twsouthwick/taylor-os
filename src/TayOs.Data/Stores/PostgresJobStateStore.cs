using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

internal sealed class PostgresJobStateStore : IJobStateStore
{
    public Task<bool> IsCompletedAsync(TayOsDbContextBase db, Guid id, JobKind kind, string alias, CancellationToken ct) =>
        db.Set<Job>().AnyAsync(j => j.Id == id && j.Kind == kind && j.ConnectionAlias == alias
            && j.Status == WorkItemStatus.Completed, ct);

    public async Task<bool> HoldsLeaseAsync(TayOsDbContextBase db, JobLease lease, bool lockForCommit, CancellationToken ct)
    {
        if (db.CurrentOwnerId != lease.OwnerId || db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The job lease requires its owner's transaction.");
        }
        if (lockForCommit)
        {
            return await lease.LockAsync(db, ct) == JobLeaseState.Held;
        }
        return await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS(SELECT 1 FROM jobs WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId}
                AND "Status" = 'Running' AND "LeaseToken" = {lease.Token}
                AND "LeaseUntil" > clock_timestamp() AND NOT "CancelRequested") AS "Value"
            """).SingleAsync(ct);
    }

    public Task<DateTimeOffset> DatabaseTimeAsync(TayOsDbContextBase db, CancellationToken ct) =>
        PostgresJobSystemStore.DatabaseTimeAsync(db, ct);
}

internal static class JobStateStoreRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddJobStateStore()
        {
            builder.Builder.Services.TryAddSingleton<IJobStateStore, PostgresJobStateStore>();
            return builder;
        }
    }
}
