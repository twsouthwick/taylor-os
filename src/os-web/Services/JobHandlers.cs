using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record JobOutcome(JobResult Result, string Message);

internal interface IJobHandler<TPayload>
{
    Task<JobOutcome> RunAsync(TPayload payload, JobExecution execution, CancellationToken cancellationToken);
}

internal sealed class JobExecution(JobSnapshot job, IJobLeaseStore leases, ILogger? log = null)
{
    public Guid Id => job.Id;
    public Guid ExecutionId => job.ExecutionId;
    public Guid OwnerId => job.OwnerId;
    public TayOsUser User => RequireUser(job);
    public string? ConnectionAlias => job.ConnectionAlias;
    public JobKind Kind => job.Kind;
    internal JobLease Lease => new(job.OwnerId, job.Id, job.LeaseToken);
    public int Checkpoint { get; private set; } = job.Checkpoint;
    public int Progress { get; private set; } = job.Progress;
    public JobResult? PartialResult { get; } = job.Result is null ? null : leases.ReadResult(job);

    public ILogger Log { get; } = log ?? NullLogger.Instance;

    internal static TayOsUser RequireUser(JobSnapshot job) => job.ExecutionUser is { } user && user.Id == job.OwnerId
        ? user
        : throw new UnauthorizedAccessException("A claimed Taylor OS job owner is required.");

    public Task ReportAsync(int checkpoint, int progress, string message, JobResult partialResult, CancellationToken cancellationToken) =>
        ReportCoreAsync(checkpoint, progress, message, partialResult, false, cancellationToken);

    internal Task ReportCalendarReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult) =>
        ReportCoreAsync(checkpoint, progress, message, partialResult, true, CancellationToken.None);

    private async Task ReportCoreAsync(int checkpoint, int progress, string message, JobResult partialResult,
        bool calendarReceipt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (checkpoint <= Checkpoint || progress < Progress || progress >= 100)
        {
            throw new ArgumentOutOfRangeException(nameof(checkpoint),
                "The checkpoint must advance and progress cannot decrease or reach 100.");
        }

        var saved = calendarReceipt
            ? await leases.CheckpointCalendarReceiptAsync(job, checkpoint, progress, message, partialResult, cancellationToken)
            : await leases.CheckpointAsync(job, checkpoint, progress, message, partialResult, cancellationToken);
        if (!saved)
        {
            throw new OperationCanceledException("The job was cancelled or its lease was lost.", cancellationToken);
        }

        Checkpoint = checkpoint;
        Progress = progress;
        Log.LogInformation("Checkpoint {Checkpoint} saved ({Progress}% complete).", checkpoint, progress);
    }
}

internal sealed record JobHandlerRegistration(
    JobKind Kind,
    bool ReplaySafe,
    Func<IServiceProvider, string, JobExecution, CancellationToken, Task<JobOutcome>> RunAsync)
{
    public static JobHandlerRegistration For<TPayload>(JobKind kind, bool replaySafe = false) where TPayload : notnull =>
        new(kind, replaySafe, (services, json, execution, ct) =>
        {
            var payload = JsonSerializer.Deserialize<TPayload>(json)
                ?? throw new JsonException($"Missing payload for {kind}.");
            return services.GetRequiredService<IJobHandler<TPayload>>().RunAsync(payload, execution, ct);
        });

    /// <summary>Routes one job kind to a specific handler type when several kinds share a payload type.</summary>
    public static JobHandlerRegistration For<TPayload, THandler>(JobKind kind, bool replaySafe = false)
        where TPayload : notnull where THandler : IJobHandler<TPayload> =>
        new(kind, replaySafe, (services, json, execution, ct) =>
        {
            var payload = JsonSerializer.Deserialize<TPayload>(json)
                ?? throw new JsonException($"Missing payload for {kind}.");
            return services.GetRequiredService<THandler>().RunAsync(payload, execution, ct);
        });
}

/// <summary>
/// A handler failure the worker maps to a durable Jobs state. <see cref="UserMessage"/> is shown to the
/// owner and persisted, so it must be actionable and must never contain credentials, prompts or mail text.
/// </summary>
internal abstract class JobFailureException(string errorCode, string? userMessage) : Exception(userMessage)
{
    public string ErrorCode { get; } = errorCode;
    public string? UserMessage { get; } = userMessage;
}

internal sealed class TransientJobException(string? userMessage = null, string errorCode = "transient_failure")
    : JobFailureException(errorCode, userMessage);

internal sealed class JobReconnectException(string? userMessage = null, string errorCode = "reconnect")
    : JobFailureException(errorCode, userMessage);

internal static class AccountFeatureFailures
{
    /// <summary>
    /// Maps a missing account feature to a job failure: one the grant or settings don't allow needs a reconnect in Accounts,
    /// and one the provider can't do fails permanently.
    /// </summary>
    public static JobFailureException ToJobFailure(this AccountFeatureUnavailableException exception) =>
        exception.Reason == AccountFeatureUnavailableReason.NotAllowed
            ? new JobReconnectException("Reconnect the account in Accounts to allow this.", "feature_not_allowed")
            : new JobFailedException("feature_not_supported", $"{exception.Provider.Label} accounts don't support this.");
}

/// <summary>A permanent, explained failure. Retrying without a change from the owner won't help.</summary>
internal sealed class JobFailedException(string errorCode, string userMessage)
    : JobFailureException(errorCode, userMessage);

internal sealed class SyntheticDashboardJobHandler : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken cancellationToken)
    {
        var result = execution.PartialResult ?? new JobResult([], [], 0, 0);
        var steps = execution.Kind switch
        {
            JobKind.SyncInbox => new[] { "Loaded sample inbox messages" },
            JobKind.ClassifyMessages => new[] { "Loaded sample inbox messages", "Saved sample suggestions" },
            _ => new[] { "Reviewed sample workspace data" }
        };

        for (var index = execution.Checkpoint; index < steps.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var summary = new TabSummary($"{execution.Id}-{index}", payload.Title, steps[index], payload.Description, payload.Source);
            result = result with { Summaries = [.. result.Summaries, summary], SuccessfulSteps = result.SuccessfulSteps + 1 };
            await execution.ReportAsync(index + 1, (index + 1) * 90 / steps.Length, steps[index], result, cancellationToken);
        }

        if (execution.Kind is JobKind.ClassifyMessages)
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
