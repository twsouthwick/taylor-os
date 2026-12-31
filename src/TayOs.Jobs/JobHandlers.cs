using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

/// <summary>The worker's attempt of one claimed job, fenced by its lease in PostgreSQL.</summary>
internal sealed class WorkerJobContext(JobSnapshot job, ITayOsUser user, JobConnection connection, IJobLeaseStore leases,
    ILogger? log = null, AccountSyncStore? sync = null)
    : JobContext(new JobInfo(job.Id, job.ExecutionId, job.Kind, job.Attempts, job.ConnectionAlias,
        new JobLease(job.OwnerId, job.Id, job.LeaseToken)), user, connection, job.Checkpoint, job.Progress, log)
{
    public override JobResult? PartialResult { get; } = job.Result is null ? null : leases.ReadResult(job);

    public override Task<IAccountSyncRun> OpenAccountSyncAsync(Guid grantRevision, CancellationToken ct) =>
        sync is null ? base.OpenAccountSyncAsync(grantRevision, ct) : sync.OpenAsync(User, Job, grantRevision, Log, ct);

    protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
        CancellationToken cancellationToken) =>
        leases.CheckpointAsync(job, checkpoint, progress, message, partialResult, cancellationToken);

    protected override Task<bool> SaveWriteReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult,
        CancellationToken cancellationToken) =>
        leases.CheckpointWriteReceiptAsync(job, checkpoint, progress, message, partialResult, cancellationToken);
}

/// <summary>Runs the platform's sample dashboard analysis. It reads no provider data and changes nothing.</summary>
internal sealed class SyntheticDashboardJobHandler : IJobHandler<DashboardJobPayload>
{
    private const string Step = "Reviewed sample workspace data";

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        var result = context.PartialResult ?? new JobResult([], [], 0, 0);
        if (context.Checkpoint == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var summary = new TabSummary($"{context.Job.Id}-0", payload.Title, Step, payload.Description, payload.Source);
            result = result with { Summaries = [.. result.Summaries, summary], SuccessfulSteps = result.SuccessfulSteps + 1 };
            await context.ReportAsync(1, 90, Step, result, cancellationToken);
        }

        return new JobOutcome(result, "Synthetic run complete. No provider changes were made.");
    }
}
