using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Services;
/// <summary>
/// Lease operations: claim, renewal, checkpoints, finish and cancel. These use direct SQL on purpose, not for style:
/// <list type="bullet">
/// <item>Claims pick a lane head with <c>FOR UPDATE SKIP LOCKED</c>, so concurrent workers never claim the same job or
/// wait on each other, and an advisory lock serializes the capacity count with renewals.</item>
/// <item>Renewal, checkpoint and finish are single conditional <c>UPDATE</c>s fenced on the lease token, an unexpired
/// lease and the cancel flag, all checked against <c>clock_timestamp()</c>. Database time keeps fences correct when web
/// and worker clocks drift, and one statement means a lost lease can never write.</item>
/// <item>Finish ends the attempt's running Copilot sessions in the same statement, from the job's final status.</item>
/// <item>Cancel marks a queued job cancelled, or asks a running one to stop, in one statement.</item>
/// </list>
/// Admission and coalescing are in PostgresJobQueue.cs and <see cref="JobAdmission"/>.
/// </summary>
internal sealed partial class PostgresJobQueue
{
    public async Task<bool> CancelAsync(Guid ownerId, Guid id, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs
            SET "CancelRequested" = true, "UpdatedAt" = clock_timestamp(),
                "Status" = CASE WHEN "Status" = 'Queued' THEN 'Cancelled' ELSE "Status" END,
                "CompletedAt" = CASE WHEN "Status" = 'Queued' THEN clock_timestamp() ELSE NULL END,
                "Error" = CASE WHEN "Status" = 'Queued' THEN NULL ELSE "Error" END,
                "Message" = CASE WHEN "Status" = 'Queued' THEN 'Cancelled.' ELSE 'Cancellation requested.' END
            WHERE "OwnerId" = {ownerId} AND "Id" = {id} AND "Status" IN ('Queued', 'Running') AND NOT "CancelRequested"
            """, ct);
        if (updated != 0)
        {
            signals.Worker.Pulse();
            changes.Publish(ownerId, ChangeTopic.Jobs);
        }

        return updated != 0;
    }

    public async Task<JobSnapshot?> ClaimAsync(CancellationToken ct)
    {
        // The dispatcher must consider all owners before it can bind the selected job's execution user.
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockCapacityAsync(db, ct);
        var now = await DatabaseTimeAsync(db, ct);
        if (await db.Jobs.IgnoreQueryFilters().CountAsync(j => j.Status == WorkItemStatus.Running && j.LeaseUntil > now, ct)
            >= _options.MaxConcurrency)
        {
            return null;
        }

        // A delayed or locked lane head still blocks later work in that lane.
        var candidates = await db.Jobs.FromSql($"""
            SELECT j.* FROM jobs AS j
            WHERE ((j."Status" = 'Queued' AND j."AvailableAt" <= {now})
                   OR (j."Status" = 'Running' AND j."LeaseUntil" <= {now}))
              AND NOT EXISTS (
                  SELECT 1 FROM jobs AS earlier
                  WHERE earlier."OwnerId" = j."OwnerId" AND earlier."Lane" = j."Lane"
                    AND earlier."Sequence" < j."Sequence" AND earlier."Status" IN ('Queued', 'Running'))
            ORDER BY j."Sequence"
            LIMIT 1 FOR UPDATE OF j SKIP LOCKED
            """).IgnoreQueryFilters().ToListAsync(ct);
        if (candidates.SingleOrDefault() is not Job job)
        {
            return null;
        }

        db.SetOwner(job.OwnerId);
        job.UpdatedAt = now;
        if (job.CancelRequested || (job.Status == WorkItemStatus.Running && (!job.ReplaySafe || job.Attempts >= _options.MaxAttempts)))
        {
            job.Status = job.CancelRequested ? WorkItemStatus.Cancelled : WorkItemStatus.Failed;
            job.Message = job.CancelRequested ? "Cancelled."
                : job.ReplaySafe ? "The job lost its lease and exhausted its attempts."
                : "The outcome is unknown. Reconcile it or create a new preview before trying again.";
            job.Error = job.CancelRequested ? null : "lease_expired";
            job.CompletedAt = now;
            job.LeaseToken = null;
            job.LeaseUntil = null;
        }
        else
        {
            job.Status = WorkItemStatus.Running;
            job.Attempts++;
            job.StartedAt ??= now;
            job.LeaseUntil = now + _options.LeaseDuration;
            job.LeaseToken = Guid.NewGuid();
            job.Message = job.Attempts == 1 ? "Running." : $"Running attempt {job.Attempts}.";
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        var snapshot = job.ToSnapshot();
        return snapshot.Status == WorkItemStatus.Running
            ? snapshot with { ExecutionUser = TayOsUser.FromClaimedJob(snapshot.OwnerId) }
            : snapshot;
    }

    public async Task<bool> RenewAsync(JobSnapshot job, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(job.OwnerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockCapacityAsync(db, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs SET "LeaseUntil" = clock_timestamp() + {_options.LeaseDuration}
            WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
              AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp()
              AND (NOT "CancelRequested" OR {job.Kind == JobKind.ApplyCalendarChanges})
            """, ct);
        await transaction.CommitAsync(ct);
        return updated != 0;
    }

    public Task<bool> CheckpointAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct) =>
        CheckpointCoreAsync(job, checkpoint, progress, message, result, allowAfterCancellation: false, ct);

    public Task<bool> CheckpointCalendarReceiptAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct) =>
        CheckpointCoreAsync(job, checkpoint, progress, message, result,
            allowAfterCancellation: job.Kind == JobKind.ApplyCalendarChanges, ct);

    private async Task<bool> CheckpointCoreAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result,
        bool allowAfterCancellation, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(job.OwnerId, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs SET "Checkpoint" = {checkpoint}, "Progress" = {progress}, "Message" = {message},
                            "Result" = CAST({cache.SealJobResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result))} AS jsonb),
                            "UpdatedAt" = clock_timestamp()
            WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
              AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp()
              AND (NOT "CancelRequested" OR {allowAfterCancellation})
            """, ct);
        if (updated != 0)
        {
            changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        }

        return updated != 0;
    }

    public async Task<bool> FinishAsync(JobSnapshot job, WorkItemStatus status, string message, string? error,
        JobResult? result, TimeSpan delay, CancellationToken ct, bool requireCancellation = false)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(job.OwnerId, ct);
        // The attempt's running Copilot sessions end in the same statement, from the job's final status.
        var updated = (await db.Database.SqlQuery<int>($"""
            WITH finished AS (
                UPDATE jobs
                SET "Status" = CASE WHEN "CancelRequested" THEN 'Cancelled' ELSE {status.ToString()} END,
                    "Message" = CASE WHEN "CancelRequested" THEN 'Cancelled.' ELSE {message} END,
                    "Error" = CASE WHEN "CancelRequested" THEN NULL ELSE {error} END,
                    "Result" = CASE WHEN "CancelRequested" THEN "Result"
                               ELSE COALESCE(CAST({(result is null ? null : cache.SealJobResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result)))} AS jsonb), "Result") END,
                    "Progress" = CASE WHEN NOT "CancelRequested" AND {status == WorkItemStatus.Completed} THEN 100 ELSE "Progress" END,
                    "UpdatedAt" = clock_timestamp(), "AvailableAt" = clock_timestamp() + {delay},
                    "CompletedAt" = CASE WHEN NOT "CancelRequested" AND {status == WorkItemStatus.Queued} THEN NULL ELSE clock_timestamp() END,
                    "LeaseToken" = NULL, "LeaseUntil" = NULL
                WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
                  AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp()
                  AND (NOT {requireCancellation} OR "CancelRequested")
                RETURNING "OwnerId", "Id", "Attempts", "Status"),
            ended AS (
                UPDATE copilot_sessions AS s
                SET "Status" = CASE f."Status" WHEN 'Completed' THEN 'Completed' WHEN 'Cancelled' THEN 'Cancelled' ELSE 'Failed' END,
                    "EndedAtUtc" = clock_timestamp()
                FROM finished AS f
                WHERE s."OwnerId" = f."OwnerId" AND s."JobId" = f."Id" AND s."Attempt" = f."Attempts" AND s."Status" = 'Running'
                RETURNING 1)
            SELECT count(*)::int AS "Value" FROM finished
            """).ToListAsync(ct)).Single();
        if (updated != 0)
        {
            signals.Worker.Pulse();
            if (status == WorkItemStatus.Completed && job.Kind is JobKind.SyncInbox or JobKind.TriageInbox)
                signals.InboxSchedule.Pulse();
            changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        }

        return updated != 0;
    }

    private static Task LockCapacityAsync(TayOsDbContext db, CancellationToken ct) =>
        // Serialize capacity checks with renewals so an uncommitted renewal cannot hide an occupied slot.
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('taylor-os:web-job-capacity', 0))", ct);

    private static async Task<DateTimeOffset> DatabaseTimeAsync(TayOsDbContext db, CancellationToken ct) =>
        (await db.Database.SqlQuery<DateTimeOffset>($"""SELECT clock_timestamp() AS "Value" """).ToListAsync(ct)).Single();
}
