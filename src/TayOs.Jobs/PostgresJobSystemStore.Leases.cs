using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

/// <summary>
/// System lease operations: renewal, checkpoints and finish.
/// <list type="bullet">
/// <item>Renewal, checkpoint and finish are single conditional <c>UPDATE</c>s fenced on the lease token, an unexpired
/// lease and the cancel flag, all checked against <c>clock_timestamp()</c>. Database time keeps fences correct when web
/// and worker clocks drift, and one statement means a lost lease can never write.</item>
/// <item>Finish ends the attempt's running Copilot sessions in the same statement, from the job's final status.</item>
/// </list>
/// Admission and coalescing are in PostgresJobQueue.cs and <see cref="JobAdmission"/>.
/// </summary>
internal sealed partial class PostgresJobSystemStore
{
    public JobResult? ReadResult(JobSnapshot job) => cache.ReadResult(job);

    public bool PreservesWriteReceipts(JobKind kind) => _receiptKinds.Contains(kind);

    public async Task<bool> IsCancellationRequestedAsync(JobSnapshot job, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM jobs.jobs
                WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id}
                  AND "LeaseToken" = {job.LeaseToken} AND "CancelRequested"
            ) AS "Value"
            """).SingleAsync(ct);
    }

    public async Task<bool> RenewAsync(JobSnapshot job, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockCapacityAsync(db, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs.jobs SET "LeaseUntil" = clock_timestamp() + {_options.LeaseDuration}
            WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
              AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp()
              AND (NOT "CancelRequested" OR {PreservesWriteReceipts(job.Kind)})
            """, ct);
        await transaction.CommitAsync(ct);
        return updated != 0;
    }

    public Task<bool> CheckpointAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct) =>
        CheckpointCoreAsync(job, checkpoint, progress, message, result, allowAfterCancellation: false, ct);

    public Task<bool> CheckpointWriteReceiptAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct) =>
        PreservesWriteReceipts(job.Kind)
            ? CheckpointCoreAsync(job, checkpoint, progress, message, result, allowAfterCancellation: true, ct)
            : throw new InvalidOperationException($"Write receipts are not registered for {job.Kind}.");

    private async Task<bool> CheckpointCoreAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result,
        bool allowAfterCancellation, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs.jobs SET "Checkpoint" = {checkpoint}, "Progress" = {progress}, "Message" = {message},
                            "Result" = CAST({cache.SealResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result))} AS jsonb),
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
        await using var db = await contexts.CreateDbContextAsync(ct);
        // The attempt's running Copilot sessions end in the same statement, from the job's final status.
        var updated = (await db.Database.SqlQuery<int>($"""
            WITH finished AS (
                UPDATE jobs.jobs
                SET "Status" = CASE WHEN "CancelRequested" THEN 'Cancelled' ELSE {status.ToString()} END,
                    "Message" = CASE WHEN "CancelRequested" THEN 'Cancelled.' ELSE {message} END,
                    "Error" = CASE WHEN "CancelRequested" THEN NULL ELSE {error} END,
                    "Result" = CASE WHEN "CancelRequested" THEN "Result"
                               ELSE COALESCE(CAST({(result is null ? null : cache.SealResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result)))} AS jsonb), "Result") END,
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
            if (status == WorkItemStatus.Completed)
            {
                foreach (var observer in completionObservers ?? [])
                {
                    observer.OnCompleted(job.OwnerId, job.Kind, job.ConnectionAlias);
                }
            }
            changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        }

        return updated != 0;
    }

    internal static Task LockCapacityAsync(TayOsDbContextBase db, CancellationToken ct) =>
        // Serialize capacity checks with renewals so an uncommitted renewal cannot hide an occupied slot.
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('taylor-os:web-job-capacity', 0))", ct);

    internal static async Task<DateTimeOffset> DatabaseTimeAsync(TayOsDbContextBase db, CancellationToken ct) =>
        (await db.Database.SqlQuery<DateTimeOffset>($"""SELECT clock_timestamp() AS "Value" """).ToListAsync(ct)).Single();
}
