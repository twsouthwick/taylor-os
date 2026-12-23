using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

/// <summary>
/// System lease operations: renewal, checkpoints and finish.
/// <list type="bullet">
/// <item>Renewal, checkpoint and finish are single conditional <c>UPDATE</c>s fenced on the lease token, an unexpired
/// lease and the cancel flag, checked against the database clock. Database time keeps fences correct when web
/// and worker clocks drift, and one statement means a lost lease can never write.</item>
/// <item>Finish tells each <see cref="IJobAttemptObserver"/> the attempt's final status in the same transaction.</item>
/// </list>
/// Admission and coalescing are in JobQueue.cs and <see cref="JobAdmission"/>.
/// </summary>
internal sealed partial class JobSystemStore
{
    public JobResult? ReadResult(JobSnapshot job) => cache.ReadResult(job);

    public bool PreservesWriteReceipts(JobKind kind) => _receiptKinds.Contains(kind);

    public async Task<bool> IsCancellationRequestedAsync(JobSnapshot job, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.JobOperations.IsCancellationRequestedAsync(db, job.Lease, ct);
    }

    public async Task<bool> RenewAsync(JobSnapshot job, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.JobOperations.LockCapacityAsync(db, ct);
        var updated = await db.JobOperations.RenewAsync(db, job.Lease, _options.LeaseDuration, PreservesWriteReceipts(job.Kind), ct);
        await transaction.CommitAsync(ct);
        return updated;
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
        var sealedResult = cache.SealResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result));
        var updated = await db.JobOperations.CheckpointAsync(db, job.Lease, checkpoint, progress, message, sealedResult,
            allowAfterCancellation, ct);
        if (updated)
        {
            changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        }

        return updated;
    }

    public async Task<bool> FinishAsync(JobSnapshot job, WorkItemStatus status, string message, string? error,
        JobResult? result, TimeSpan delay, CancellationToken ct, bool requireCancellation = false)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var sealedResult = result is null ? null : cache.SealResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result));
        var finished = await db.JobOperations.FinishAsync(db, job.Lease, status, message, error, sealedResult, delay,
            requireCancellation, ct);
        if (finished is { } attempt)
        {
            foreach (var observer in attemptObservers ?? [])
            {
                await observer.OnAttemptFinishedAsync(db, job.OwnerId, job.Id, attempt.Attempts, attempt.Status, ct);
            }
        }
        await transaction.CommitAsync(ct);
        var updated = finished.HasValue;
        if (updated)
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

        return updated;
    }
}
