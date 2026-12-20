using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

internal sealed class PostgresJobStateStore(ProtectedCache cache) : IJobStateStore
{
    public Task<JobLeaseState> LockLeaseAsync(TayOsDbContextBase db, JobLease lease, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The job lease requires its owner's transaction.");
        }
        return lease.LockAsync(db, ct);
    }

    public IQueryable<JobState> Query(TayOsDbContextBase db) =>
        // Composed into module queries, so it doesn't use AsNoTracking, which would apply to the whole query.
        (db.CurrentOwnerId is null ? db.Set<Job>().IgnoreQueryFilters() : db.Set<Job>()).Select(job => new JobState
        {
            Id = job.Id, OwnerId = job.OwnerId, ExecutionId = job.ExecutionId, Sequence = job.Sequence, Kind = job.Kind,
            ConnectionAlias = job.ConnectionAlias, Status = job.Status, Payload = job.Payload, Message = job.Message,
            Result = job.Result, CreatedAt = job.CreatedAt, UpdatedAt = job.UpdatedAt, CompletedAt = job.CompletedAt
        });

    public bool TryReadResult(JobState job, out JobResult? result) => cache.TryReadJobResult(new JobSnapshot
    {
        Id = job.Id, ExecutionId = job.ExecutionId, OwnerId = job.OwnerId, ConnectionAlias = job.ConnectionAlias,
        Kind = job.Kind, Payload = job.Payload, Status = job.Status, Result = job.Result
    }, out result);

    public async Task<bool> SetResultAsync(TayOsDbContextBase db, Guid jobId, JobResult result, CancellationToken ct)
    {
        var job = await db.Set<Job>().SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null)
        {
            return false;
        }
        job.Result = cache.SealJobResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result));
        await db.SaveChangesAsync(ct);
        return true;
    }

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
