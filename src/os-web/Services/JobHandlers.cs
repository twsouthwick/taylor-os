using TayOs.Cards;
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

    protected override Task<bool> SaveWriteReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult,
        CancellationToken cancellationToken) =>
        leases.CheckpointWriteReceiptAsync(job, checkpoint, progress, message, partialResult, cancellationToken);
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
            const string title = "Review sample follow-up";
            const string description = "Synthetic suggestion only; no provider was contacted.";
            var recommendation = new RecommendationItem($"{execution.Id}-review", title, description, Priority: 2, Source: payload.Source)
                .WithCard(Card.Create()
                    .Text(title, heading: true)
                    .Text(description, subtle: true)
                    .Facts(new Fact("Mailbox", payload.Source), new Fact("Suggested step", "Reply"))
                    .Build($"{title}: {description}"));
            result = (result with { Recommendations = [recommendation] }).WithCard(Card.Create()
                .Text("Sample inbox classified", heading: true)
                .Facts([.. result.Summaries.Select((summary, index) => new Fact($"Step {index + 1}", summary.Value))])
                .Text("No provider changes were made.", subtle: true)
                .Build("Sample inbox classified. No provider changes were made."));
        }

        return new JobOutcome(result, "Synthetic run complete. No provider changes were made.");
    }
}
