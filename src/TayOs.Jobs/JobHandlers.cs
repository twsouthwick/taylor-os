using TayOs.Cards;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

/// <summary>The worker's attempt of one claimed job, fenced by its lease in PostgreSQL.</summary>
internal sealed class WorkerJobContext(JobSnapshot job, ITayOsUser user, JobConnection connection, IJobLeaseStore leases,
    ILogger? log = null)
    : JobContext(new JobInfo(job.Id, job.ExecutionId, job.Kind, job.Attempts, job.ConnectionAlias,
        new JobLease(job.OwnerId, job.Id, job.LeaseToken)), user, connection, job.Checkpoint, job.Progress, log)
{
    public override JobResult? PartialResult { get; } = job.Result is null ? null : leases.ReadResult(job);

    protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
        CancellationToken cancellationToken) =>
        leases.CheckpointAsync(job, checkpoint, progress, message, partialResult, cancellationToken);

    protected override Task<bool> SaveWriteReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult,
        CancellationToken cancellationToken) =>
        leases.CheckpointWriteReceiptAsync(job, checkpoint, progress, message, partialResult, cancellationToken);
}

internal sealed class SyntheticDashboardJobHandler : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        var result = context.PartialResult ?? new JobResult([], [], 0, 0);
        var steps = context.Job.Kind == MailJobKinds.SyncInbox ? ["Loaded sample inbox messages"]
            : context.Job.Kind == MailJobKinds.ClassifyMessages ? ["Loaded sample inbox messages", "Saved sample suggestions"]
            : new[] { "Reviewed sample workspace data" };

        for (var index = context.Checkpoint; index < steps.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var summary = new TabSummary($"{context.Job.Id}-{index}", payload.Title, steps[index], payload.Description, payload.Source);
            result = result with { Summaries = [.. result.Summaries, summary], SuccessfulSteps = result.SuccessfulSteps + 1 };
            await context.ReportAsync(index + 1, (index + 1) * 90 / steps.Length, steps[index], result, cancellationToken);
        }

        if (context.Job.Kind == MailJobKinds.ClassifyMessages)
        {
            const string title = "Review sample follow-up";
            const string description = "Synthetic suggestion only; no provider was contacted.";
            var recommendation = new RecommendationItem($"{context.Job.Id}-review", title, description, Priority: 2, Source: payload.Source)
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
