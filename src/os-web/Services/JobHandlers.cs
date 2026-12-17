using System.Text.Json;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record JobResult(
    IReadOnlyList<TabSummary> Summaries,
    IReadOnlyList<RecommendationItem> Recommendations,
    int SuccessfulSteps,
    int FailedSteps);

internal sealed record JobOutcome(JobResult Result, string Message);

internal interface IJobHandler<TPayload>
{
    Task<JobOutcome> RunAsync(TPayload payload, JobExecution execution, CancellationToken cancellationToken);
}

internal sealed class JobExecution(Job job, PostgresJobQueue queue)
{
    public Guid Id => job.Id;
    public Guid ExecutionId => job.ExecutionId;
    public Guid OwnerId => job.OwnerId;
    public string? ConnectionAlias => job.ConnectionAlias;
    public JobKind Kind => job.Kind;
    public int Checkpoint => job.Checkpoint;
    public JobResult? PartialResult { get; } = job.Result is null ? null : JsonSerializer.Deserialize<JobResult>(job.Result);

    public async Task ReportAsync(int checkpoint, int progress, string message, JobResult partialResult, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (checkpoint <= job.Checkpoint || progress < job.Progress || progress >= 100)
        {
            throw new ArgumentOutOfRangeException(nameof(checkpoint),
                "The checkpoint must advance and progress cannot decrease or reach 100.");
        }

        if (!await queue.CheckpointAsync(job, checkpoint, progress, message, partialResult, cancellationToken))
        {
            throw new OperationCanceledException("The job was cancelled or its lease was lost.", cancellationToken);
        }

        job.Checkpoint = checkpoint;
        job.Progress = progress;
    }
}

internal sealed record JobHandlerRegistration(
    JobKind Kind,
    bool ReplaySafe,
    Func<IServiceProvider, string, JobExecution, CancellationToken, Task<JobOutcome>> RunAsync)
{
    public static JobHandlerRegistration For<TPayload>(JobKind kind, bool replaySafe = false) where TPayload : notnull =>
        For<TPayload, IJobHandler<TPayload>>(kind, replaySafe);

    /// <summary>Routes a kind to a specific handler type when kinds share a payload type.</summary>
    public static JobHandlerRegistration For<TPayload, THandler>(JobKind kind, bool replaySafe = false)
        where TPayload : notnull where THandler : IJobHandler<TPayload> =>
        new(kind, replaySafe, (services, json, execution, ct) =>
        {
            var payload = JsonSerializer.Deserialize<TPayload>(json)
                ?? throw new JsonException($"Missing payload for {kind}.");
            return services.GetRequiredService<THandler>().RunAsync(payload, execution, ct);
        });
}

// Only these server-created values are persisted. Do not put delegated credentials in job payloads.
internal sealed record DashboardJobPayload(string Source, string Title, string? Description);

internal sealed class TransientJobException : Exception;
internal sealed class JobReconnectException : Exception;

internal sealed class SyntheticDashboardJobHandler : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken cancellationToken)
    {
        var result = execution.PartialResult ?? new JobResult([], [], 0, 0);
        var steps = execution.Kind switch
        {
            JobKind.SyncInbox => new[] { "Loaded sample inbox messages" },
            JobKind.SyncCalendar => new[] { "Loaded sample calendar events" },
            JobKind.ClassifyMessages => new[] { "Loaded sample inbox messages", "Saved sample suggestions" },
            JobKind.BuildCleanupPreview => new[] { "Prepared sample cleanup recommendations" },
            JobKind.ApplyCleanupPlan => new[] { "Simulated the confirmed cleanup plan; no mailbox changes were made" },
            _ => new[] { "Reviewed sample workspace data" }
        };

        for (var index = execution.Checkpoint; index < steps.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var summary = new TabSummary($"{execution.Id}-{index}", payload.Title, steps[index], payload.Description, payload.Source);
            result = result with { Summaries = [.. result.Summaries, summary], SuccessfulSteps = result.SuccessfulSteps + 1 };
            await execution.ReportAsync(index + 1, (index + 1) * 90 / steps.Length, steps[index], result, cancellationToken);
        }

        if (execution.Kind is JobKind.ClassifyMessages or JobKind.BuildCleanupPreview)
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
