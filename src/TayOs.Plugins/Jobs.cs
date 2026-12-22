using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Cards;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// What a job produced: the dashboard summaries and recommendations, and how many steps succeeded or failed. It is saved,
/// protected at rest, as the job's checkpointed or final result.
/// </summary>
public sealed record JobResult(
    IReadOnlyList<TabSummary> Summaries,
    IReadOnlyList<RecommendationItem> Recommendations,
    int SuccessfulSteps,
    int FailedSteps)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NewsGroupedDigest? NewsDigest { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InboxBriefing? InboxBriefing { get; init; }

    /// <summary>
    /// Optional Adaptive Card JSON shown in place of <see cref="Summaries"/>, which stay the fallback when the card is missing
    /// or fails validation. Set it with <see cref="WithCard"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CardJson { get; init; }

    /// <summary>A copy of this result that shows <paramref name="card"/>, built with <see cref="Card.Create"/>.</summary>
    public JobResult WithCard(Card card) => this with { CardJson = CardWriter.Write(card) };

    /// <summary>Other named result sections, saved as top-level JSON properties. Use <see cref="GetSection{T}"/> and <see cref="WithSection{T}"/>.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Sections { get; init; }

    /// <summary>The section saved as <paramref name="name"/>, or null when there isn't one.</summary>
    public T? GetSection<T>(string name) where T : class =>
        Sections?.TryGetValue(name, out var value) == true ? value.Deserialize<T>() : null;

    /// <summary>A copy of this result with <paramref name="value"/> saved as <paramref name="name"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="name"/> is one of the result's own properties.</exception>
    public JobResult WithSection<T>(string name, T value) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (ReservedNames.Contains(name))
        {
            throw new ArgumentException($"\"{name}\" is a job result property, not a section name.", nameof(name));
        }
        return this with
        {
            Sections = new(Sections ?? [], StringComparer.Ordinal) { [name] = JsonSerializer.SerializeToElement(value) }
        };
    }

    // Deserialization binds these properties case-insensitively when a caller allows it, so reserve every casing.
    private static readonly HashSet<string> ReservedNames = new(
        typeof(JobResult).GetProperties().Where(property => property.Name != nameof(Sections)).Select(property => property.Name),
        StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// The payload of a dashboard-shaped job: the labels shown with its progress, and the server-checked inputs the platform
/// queue saves for the platform's own kinds. Only these values are persisted. Never put delegated credentials here.
/// </summary>
public sealed record DashboardJobPayload(string Source, string Title, string? Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MessageId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Thread = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CalendarChangeRequest? CalendarChange { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CalendarPreviewId { get; init; }

    /// <summary>An AgenticCleanupTurn's request: the owner's own words, validated by the queue. Never mail content.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CleanupChatTurn? CleanupChat { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BriefingCleanupRequest? BriefingCleanup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? InboxTriageConsentId { get; init; }
}

/// <summary>Whether a kind's jobs run on one of the owner's connections.</summary>
public enum JobConnection
{
    /// <summary>A request must name a connection the owner has, and runs on its lane unless the kind has its own.</summary>
    Required,

    /// <summary>The job covers the owner, not one connection, and a request must not name one.</summary>
    None,
}

/// <summary>A job's result and the message shown to the owner. The message must not contain credentials, prompts or mail text.</summary>
public sealed record JobOutcome(JobResult Result, string Message);

/// <summary>Runs one kind of job. Handlers are resolved in the job owner's scope.</summary>
public interface IJobHandler<TPayload>
{
    Task<JobOutcome> RunAsync(TPayload payload, JobExecution execution, CancellationToken cancellationToken);
}

/// <summary>
/// The lease one job attempt holds. Fence writes on it so they commit only while this attempt still owns the job.
/// </summary>
public readonly record struct JobLease(Guid OwnerId, Guid JobId, Guid? Token);

/// <summary>One claimed attempt of a job, running as <see cref="User"/>.</summary>
public abstract class JobExecution
{
    protected JobExecution(int checkpoint, int progress, ILogger? log)
    {
        Checkpoint = checkpoint;
        Progress = progress;
        Log = log ?? NullLogger.Instance;
    }

    public abstract Guid Id { get; }
    public abstract Guid ExecutionId { get; }
    public abstract Guid OwnerId { get; }
    public abstract TayOsUser User { get; }
    public abstract string? ConnectionAlias { get; }
    public abstract JobKind Kind { get; }
    public abstract JobLease Lease { get; }

    /// <summary>The last saved checkpoint. A retried attempt resumes after it.</summary>
    public int Checkpoint { get; private set; }
    public int Progress { get; private set; }

    /// <summary>The result saved with <see cref="Checkpoint"/>, if any.</summary>
    public abstract JobResult? PartialResult { get; }

    /// <summary>The attempt's log, which the owner can read. Never log credentials, prompts or mail text.</summary>
    public ILogger Log { get; }

    /// <summary>Saves progress. The checkpoint must advance, and progress can't decrease or reach 100.</summary>
    /// <exception cref="OperationCanceledException">The job was cancelled or its lease was lost.</exception>
    public Task ReportAsync(int checkpoint, int progress, string message, JobResult partialResult, CancellationToken cancellationToken) =>
        ReportCoreAsync(checkpoint, progress, message, partialResult,
            (job, ct) => job.SaveCheckpointAsync(checkpoint, progress, message, partialResult, ct), cancellationToken);

    /// <summary>Records a provider write's outcome while the lease still holds, even after cancellation.</summary>
    public Task ReportWriteReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult) =>
        ReportCoreAsync(checkpoint, progress, message, partialResult,
            (job, ct) => job.SaveWriteReceiptAsync(checkpoint, progress, message, partialResult, ct), CancellationToken.None);

    protected virtual Task<bool> SaveWriteReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult,
        CancellationToken cancellationToken) => throw new NotSupportedException("This execution does not support write receipts.");

    protected async Task ReportCoreAsync(int checkpoint, int progress, string message, JobResult partialResult,
        Func<JobExecution, CancellationToken, Task<bool>> save, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (checkpoint <= Checkpoint || progress < Progress || progress >= 100)
        {
            throw new ArgumentOutOfRangeException(nameof(checkpoint),
                "The checkpoint must advance and progress cannot decrease or reach 100.");
        }

        if (!await save(this, cancellationToken))
        {
            throw new OperationCanceledException("The job was cancelled or its lease was lost.", cancellationToken);
        }

        Checkpoint = checkpoint;
        Progress = progress;
        Log.LogInformation("Checkpoint {Checkpoint} saved ({Progress}% complete).", checkpoint, progress);
    }

    /// <summary>Saves a checkpoint while this attempt holds the lease. Returns false when the lease was lost or the job cancelled.</summary>
    protected abstract Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
        CancellationToken cancellationToken);
}

/// <summary>Begins a journal scope around a job attempt, when the host provides one.</summary>
public interface IJobExecutionJournal
{
    IDisposable Begin(Guid ownerId, Guid jobId, int attempt);
}

/// <summary>Reads the recent application-authored logs for one of the current owner's jobs.</summary>
public interface IJobLogReader
{
    Task<IReadOnlyList<JobLogEntry>> ReadAsync(string jobId, CancellationToken ct);
}

/// <summary>
/// A handler failure the worker maps to a durable job state. <see cref="UserMessage"/> is shown to the owner and
/// persisted, so it must be actionable and must never contain credentials, prompts or mail text.
/// </summary>
public abstract class JobFailureException(string errorCode, string? userMessage) : Exception(userMessage)
{
    public string ErrorCode { get; } = errorCode;
    public string? UserMessage { get; } = userMessage;
}

/// <summary>A temporary failure. A replay-safe job is retried with backoff until its attempts run out.</summary>
public sealed class TransientJobException(string? userMessage = null, string errorCode = "transient_failure")
    : JobFailureException(errorCode, userMessage);

/// <summary>The owner must reconnect the account before the job can succeed.</summary>
public sealed class JobReconnectException(string? userMessage = null, string errorCode = "reconnect")
    : JobFailureException(errorCode, userMessage);

/// <summary>A permanent, explained failure. Retrying without a change from the owner won't help.</summary>
public sealed class JobFailedException(string errorCode, string userMessage)
    : JobFailureException(errorCode, userMessage);

/// <summary>Which active job a new request is acknowledged as, instead of queueing another.</summary>
public enum JobCoalescing
{
    /// <summary>Every request queues its own job.</summary>
    None,

    /// <summary>The owner's newest queued or running job of the same kind, such as one digest refresh at a time.</summary>
    SameKind,

    /// <summary>The owner's oldest queued or running job of the same kind on the same connection, such as one sync per account.</summary>
    SameKindAndConnection,

    /// <summary>
    /// The owner's active job of the same kind or, for a scheduled request, the newest one that finished after the schedule
    /// was due, so a manual refresh also satisfies the schedule.
    /// </summary>
    SameKindOrFinishedSinceDue,
}

/// <summary>What happens to a kind's jobs on a connection when its owner reconnects that account.</summary>
public enum JobReconnect
{
    /// <summary>The jobs stay.</summary>
    Keep,

    /// <summary>Jobs that haven't started are deleted, so they can't run with state from the old grant.</summary>
    DeleteQueued,

    /// <summary>Every job of the kind is deleted, such as previews bound to the old grant.</summary>
    DeleteAll,
}

/// <summary>
/// How the queue admits and the worker runs one job kind. Register it with
/// <see cref="TayOsJobBuilderExtensions.AddJob{TPayload, THandler}"/>.
/// </summary>
public sealed record JobRegistration
{
    private readonly Func<IServiceProvider, string, JobExecution, CancellationToken, Task<JobOutcome>> _run;

    private JobRegistration(JobKind kind, Type payloadType,
        Func<IServiceProvider, string, JobExecution, CancellationToken, Task<JobOutcome>> run)
    {
        Kind = kind;
        PayloadType = payloadType;
        _run = run;
    }

    public JobKind Kind { get; }
    public Type PayloadType { get; }

    /// <summary>Whether a failed or interrupted attempt can run again. Writes that must not repeat are never replay-safe.</summary>
    public bool ReplaySafe { get; init; }

    /// <summary>
    /// The lane the owner's jobs of this kind run in, in queue order. Null uses the job's connection, so each account's
    /// jobs run one at a time.
    /// </summary>
    public string? Lane { get; init; }

    public JobCoalescing Coalescing { get; init; }

    /// <summary>
    /// The idempotency key for a request, or null to use its request ID. A replayed request with the same key returns
    /// the job it queued first.
    /// </summary>
    public Func<TabWorkRequest, string?>? IdempotencyKey { get; init; }

    /// <summary>Whether a request names a connection.</summary>
    public JobConnection Connection { get; init; }

    /// <summary>What happens to the kind's jobs on a connection when its owner reconnects that account.</summary>
    public JobReconnect Reconnect { get; init; }

    private Func<TabWorkRequest, string>? CreatePayloadJson { get; init; }

    /// <summary>
    /// A copy of this registration whose queued payload is built from the request by <paramref name="create"/>, on the
    /// server, rather than the platform's <see cref="DashboardJobPayload"/>. Only the returned value is saved.
    /// </summary>
    public JobRegistration WithPayload<TPayload>(Func<TabWorkRequest, TPayload> create) where TPayload : notnull
    {
        ArgumentNullException.ThrowIfNull(create);
        if (typeof(TPayload) != PayloadType)
        {
            throw new ArgumentException($"{Kind} jobs run with a {PayloadType.Name} payload, not {typeof(TPayload).Name}.", nameof(create));
        }
        return this with { CreatePayloadJson = request => JsonSerializer.Serialize(create(request)) };
    }

    /// <summary>The JSON payload this kind saves for <paramref name="request"/>, or null when the platform builds it.</summary>
    public string? CreatePayload(TabWorkRequest request) => CreatePayloadJson?.Invoke(request);

    /// <summary>The lane of one job of this kind.</summary>
    public string LaneFor(string? alias) => Lane ?? alias ?? "";

    /// <summary>Deserializes the payload and runs the handler resolved from <paramref name="services"/>.</summary>
    public Task<JobOutcome> RunAsync(IServiceProvider services, string payload, JobExecution execution, CancellationToken ct) =>
        _run(services, payload, execution, ct);

    /// <summary>A registration whose handler is resolved as <typeparamref name="THandler"/>.</summary>
    public static JobRegistration For<TPayload, THandler>(JobKind kind, bool replaySafe = false)
        where TPayload : notnull where THandler : IJobHandler<TPayload> =>
        new(kind, typeof(TPayload), (services, json, execution, ct) =>
        {
            var payload = JsonSerializer.Deserialize<TPayload>(json)
                ?? throw new JsonException($"Missing payload for {kind}.");
            return services.GetRequiredService<THandler>().RunAsync(payload, execution, ct);
        })
        {
            ReplaySafe = replaySafe
        };

    /// <summary>A registration whose handler is resolved as <see cref="IJobHandler{TPayload}"/>.</summary>
    public static JobRegistration For<TPayload>(JobKind kind, bool replaySafe = false) where TPayload : notnull =>
        For<TPayload, IJobHandler<TPayload>>(kind, replaySafe);
}

public static class TayOsJobBuilderExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers <typeparamref name="THandler"/> to run <paramref name="kind"/> jobs, and how the queue admits them.
        /// Registering a kind again keeps the first registration.
        /// </summary>
        /// <param name="replaySafe">Whether a failed or interrupted attempt can run again.</param>
        /// <param name="lane">The owner-wide lane the kind runs in, or null for the job's connection lane.</param>
        /// <param name="coalescing">Which active job a new request is acknowledged as, instead of queueing another.</param>
        /// <param name="idempotencyKey">The key a request is deduplicated by, or null to use its request ID.</param>
        /// <param name="connection">Whether a request names one of the owner's connections.</param>
        /// <param name="createPayload">
        /// Builds the saved payload from a request, on the server. Null saves a <see cref="DashboardJobPayload"/>.
        /// </param>
        /// <param name="reconnect">What happens to the kind's jobs on a connection when its account is reconnected.</param>
        public ITayOsBuilder AddJob<TPayload, THandler>(JobKind kind, bool replaySafe = false, string? lane = null,
            JobCoalescing coalescing = JobCoalescing.None, Func<TabWorkRequest, string?>? idempotencyKey = null,
            JobConnection connection = JobConnection.Required, Func<TabWorkRequest, TPayload>? createPayload = null,
            JobReconnect reconnect = JobReconnect.Keep)
            where TPayload : notnull where THandler : class, IJobHandler<TPayload>
        {
            tayOs.Builder.Services.AddJob<TPayload, THandler>(kind, replaySafe, lane, coalescing, idempotencyKey, connection, createPayload,
                reconnect);
            return tayOs;
        }
    }

    extension(IServiceCollection services)
    {
        /// <inheritdoc cref="AddJob{TPayload, THandler}(ITayOsBuilder, JobKind, bool, string?, JobCoalescing, Func{TabWorkRequest, string?}?, JobConnection, Func{TabWorkRequest, TPayload}?, JobReconnect)"/>
        public IServiceCollection AddJob<TPayload, THandler>(JobKind kind, bool replaySafe = false, string? lane = null,
            JobCoalescing coalescing = JobCoalescing.None, Func<TabWorkRequest, string?>? idempotencyKey = null,
            JobConnection connection = JobConnection.Required, Func<TabWorkRequest, TPayload>? createPayload = null,
            JobReconnect reconnect = JobReconnect.Keep)
            where TPayload : notnull where THandler : class, IJobHandler<TPayload>
        {
            if (!typeof(THandler).IsAbstract)
            {
                services.TryAddScoped<THandler>();
            }
            if (!services.Any(service => !service.IsKeyedService && service.ImplementationInstance is JobRegistration job && job.Kind == kind))
            {
                var registration = JobRegistration.For<TPayload, THandler>(kind, replaySafe) with
                {
                    Lane = lane, Coalescing = coalescing, IdempotencyKey = idempotencyKey, Connection = connection,
                    Reconnect = reconnect
                };
                services.AddSingleton(createPayload is null ? registration : registration.WithPayload(createPayload));
            }
            return services;
        }
    }
}
