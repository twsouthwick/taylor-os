using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>The worker's attempt of one claimed job, fenced by its lease in PostgreSQL.</summary>
internal sealed class WorkerJobExecution(JobSnapshot job, IJobLeaseStore leases, ILogger? log = null)
    : JobExecution(job.Checkpoint, job.Progress, log)
{
    public override Guid Id => job.Id;
    public override Guid ExecutionId => job.ExecutionId;
    public override Guid OwnerId => job.OwnerId;
    public override TayOsUser User => RequireUser(job);
    public override string? ConnectionAlias => job.ConnectionAlias;
    public override JobKind Kind => job.Kind;
    public override JobLease Lease => new(job.OwnerId, job.Id, job.LeaseToken);
    public override JobResult? PartialResult { get; } = job.Result is null ? null : leases.ReadResult(job);

    internal static TayOsUser RequireUser(JobSnapshot job) => job.ExecutionUser is { } user && user.Id == job.OwnerId
        ? user
        : throw new UnauthorizedAccessException("A claimed Taylor OS job owner is required.");

    protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
        CancellationToken cancellationToken) =>
        leases.CheckpointAsync(job, checkpoint, progress, message, partialResult, cancellationToken);

    /// <summary>Records a calendar write's receipt, even after cancellation was requested, while the lease is held.</summary>
    internal Task ReportCalendarReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult) =>
        ReportCoreAsync(checkpoint, progress, message, partialResult,
            (_, ct) => leases.CheckpointCalendarReceiptAsync(job, checkpoint, progress, message, partialResult, ct), CancellationToken.None);
}

internal sealed class SyntheticDashboardJobHandler : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken cancellationToken)
    {
        var result = execution.PartialResult ?? new JobResult([], [], 0, 0);
        var steps = execution.Kind == MailJobKinds.SyncInbox ? ["Loaded sample inbox messages"]
            : execution.Kind == MailJobKinds.ClassifyMessages ? ["Loaded sample inbox messages", "Saved sample suggestions"]
            : new[] { "Reviewed sample workspace data" };

        for (var index = execution.Checkpoint; index < steps.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var summary = new TabSummary($"{execution.Id}-{index}", payload.Title, steps[index], payload.Description, payload.Source);
            result = result with { Summaries = [.. result.Summaries, summary], SuccessfulSteps = result.SuccessfulSteps + 1 };
            await execution.ReportAsync(index + 1, (index + 1) * 90 / steps.Length, steps[index], result, cancellationToken);
        }

        if (execution.Kind == MailJobKinds.ClassifyMessages)
        {
            result = result with
            {
                Recommendations = [new RecommendationItem($"{execution.Id}-review", "Review sample follow-up",
                    "Synthetic suggestion only; no provider was contacted.", Priority: 2, Source: payload.Source)]
            };
        }

        return new JobOutcome(result, "Synthetic run complete. No provider changes were made.");
    }
}
