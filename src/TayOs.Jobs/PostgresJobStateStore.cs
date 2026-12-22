using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Jobs;

internal sealed class PostgresJobStateStore(IUserDbContextFactory contexts, ProtectedJobData cache) : IJobStateStore, IJobLifecycleStore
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
            Id = job.Id, OwnerId = job.OwnerId, ExecutionId = job.ExecutionId, Sequence = job.Sequence, Attempts = job.Attempts, Kind = job.Kind,
            ConnectionAlias = job.ConnectionAlias, Status = job.Status, Payload = job.Payload, ProtectedInput = job.ProtectedInput,
            Message = job.Message, Error = job.Error, CancelRequested = job.CancelRequested, StartedAt = job.StartedAt,
            Result = job.Result, CreatedAt = job.CreatedAt, UpdatedAt = job.UpdatedAt, CompletedAt = job.CompletedAt
        });

    public async Task<JobState?> ReadLatestAsync(JobKind kind, WorkItemStatus? status, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var jobs = Query(db).Where(job => job.Kind == kind);
        if (status is { } required)
        {
            jobs = jobs.Where(job => job.Status == required);
        }

        return await jobs.OrderByDescending(job => job.Sequence).FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<JobSourceStatus>> ReadLatestTerminalStatusesAsync(JobKind kind, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var terminal = Query(db).Where(job => job.Kind == kind
            && job.Status != WorkItemStatus.Queued && job.Status != WorkItemStatus.Running);
        var latest = terminal.GroupBy(job => job.ConnectionAlias).Select(group => group.Max(job => job.Sequence));
        return await terminal.Where(job => latest.Contains(job.Sequence))
            .Select(job => new JobSourceStatus(job.ConnectionAlias, job.Status)).ToArrayAsync(ct);
    }

    public bool TryReadResult(JobState job, out JobResult? result) => cache.TryReadResult(new JobSnapshot
    {
        Id = job.Id, ExecutionId = job.ExecutionId, OwnerId = job.OwnerId, ConnectionAlias = job.ConnectionAlias,
        Kind = job.Kind, Payload = job.Payload, Status = job.Status, Result = job.Result
    }, out result);

    public bool TryReadInput(JobState job, out string? input) => cache.TryReadInput(job, out input);

    public async Task<bool> SetResultAsync(TayOsDbContextBase db, Guid jobId, JobResult result, CancellationToken ct)
    {
        var job = await db.Set<Job>().SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null)
        {
            return false;
        }
        job.Result = cache.SealResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result));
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
            SELECT EXISTS(SELECT 1 FROM jobs.jobs WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId}
                AND "Status" = 'Running' AND "LeaseToken" = {lease.Token}
                AND "LeaseUntil" > clock_timestamp() AND NOT "CancelRequested") AS "Value"
            """).SingleAsync(ct);
    }

    public Task<DateTimeOffset> DatabaseTimeAsync(TayOsDbContextBase db, CancellationToken ct) =>
        PostgresJobSystemStore.DatabaseTimeAsync(db, ct);

    public async Task OnAccountReconnectedAsync(TayOsDbContextBase db, string alias,
        IEnumerable<JobRegistration> registrations, CancellationToken ct)
    {
        var jobs = registrations.ToArray();
        var deleteAll = jobs.Where(job => job.Reconnect == JobReconnect.DeleteAll).Select(job => job.Kind).Distinct().ToArray();
        var deleteQueued = jobs.Where(job => job.Reconnect == JobReconnect.DeleteQueued).Select(job => job.Kind).Distinct().ToArray();
        if (deleteAll.Length + deleteQueued.Length > 0)
        {
            await db.Set<Job>().Where(job => job.ConnectionAlias == alias && (deleteAll.Contains(job.Kind)
                || (deleteQueued.Contains(job.Kind) && job.Status == WorkItemStatus.Queued))).ExecuteDeleteAsync(ct);
        }

        await db.Set<Job>().Where(job => job.ConnectionAlias == alias && job.Status == WorkItemStatus.Reconnect)
            .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.Status, WorkItemStatus.Failed)
                .SetProperty(job => job.Message, "Reconnected. Waiting for the next sync."), ct);
    }

    public async Task PruneAsync(TayOsDbContextBase db, DateTimeOffset jobCutoff, CancellationToken ct)
    {
        var jobs = db.Set<Job>().IgnoreQueryFilters();
        await jobs
            .Where(job => job.CompletedAt <= jobCutoff && job.Status != WorkItemStatus.Queued && job.Status != WorkItemStatus.Running)
            .Where(job => job.Status != WorkItemStatus.Reconnect || job.ConnectionAlias == null
                || jobs.Any(later => later.OwnerId == job.OwnerId && later.ConnectionAlias == job.ConnectionAlias
                    && later.Kind == job.Kind && later.Sequence > job.Sequence))
            .ExecuteDeleteAsync(ct);
    }
}

internal static class JobStateStoreRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddJobStateStore()
        {
            builder.Builder.Services.TryAddScoped<PostgresJobStateStore>();
            builder.Builder.Services.TryAddScoped<IJobStateStore>(services => services.GetRequiredService<PostgresJobStateStore>());
            builder.Builder.Services.TryAddScoped<IJobLifecycleStore>(services => services.GetRequiredService<PostgresJobStateStore>());
            return builder;
        }
    }
}
