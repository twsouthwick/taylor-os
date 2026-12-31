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
    /// <summary>
    /// Optional Adaptive Card JSON shown in place of <see cref="Summaries"/>, which stay the fallback when the card is missing
    /// or fails validation. Set it with <see cref="WithCard"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CardJson { get; init; }

    /// <summary>The account images <see cref="CardJson"/>'s slots show. Only <see cref="WithCard"/> sets them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonInclude]
    public CardImages? CardImages { get; private init; }

    /// <summary>A copy of this result that shows <paramref name="card"/>, built with <see cref="Card.Create"/>.</summary>
    public JobResult WithCard(Card card)
    {
        var saved = CardWriter.Save(card);
        return this with { CardJson = saved.Json, CardImages = saved.Images };
    }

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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Thread = false);

/// <summary>A kind's typed input and its dashboard labels. The kind decides how to validate and build the input.</summary>
public sealed record JobPayload<TInput>(string Source, string Title, string? Description, TInput Input) where TInput : notnull
{
    /// <summary>Reads the required input from the saved job payload.</summary>
    public static JobPayload<TInput> Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected an object for the saved job payload.");
        }
        if (!root.TryGetProperty(nameof(Input), out var input)
            || input.ValueKind == JsonValueKind.Null || input.Deserialize<TInput>() is not { } value)
        {
            throw new JsonException("Missing input in the saved job payload.");
        }
        var labels = root.Deserialize<DashboardJobPayload>()!;
        return new(labels.Source, labels.Title, labels.Description, value);
    }
}

/// <summary>Whether a kind's jobs run on one of the owner's connections.</summary>
public enum JobConnection
{
    /// <summary>A request must name a connection the owner has, and runs on its lane unless the kind has its own.</summary>
    Required,

    /// <summary>The job covers the owner, not one connection, and a request must not name one.</summary>
    None,

    /// <summary>A request may name a connection the owner has. Without one the job covers the owner.</summary>
    Optional,
}

/// <summary>The fixed source and title shown with a kind's progress, instead of the ones saved in its payload.</summary>
public sealed record JobLabels(string Source, string Title);

/// <summary>
/// Adds a kind's own fields to the progress shown for one of its jobs, from the job's saved payload JSON and its readable
/// result, if any.
/// </summary>
public delegate WorkItemProgress JobProgressProjection(WorkItemProgress progress, string payload, JobResult? result);

/// <summary>A job's result and the message shown to the owner. The message must not contain credentials, prompts or mail text.</summary>
public sealed record JobOutcome(JobResult Result, string Message);

/// <summary>Runs one kind of job. Handlers are resolved in the job owner's scope.</summary>
public interface IJobHandler<TPayload>
{
    Task<JobOutcome> RunAsync(TPayload payload, JobContext context, CancellationToken cancellationToken);
}

/// <summary>
/// The lease one job attempt holds. Fence writes on it so they commit only while this attempt still owns the job.
/// </summary>
public readonly record struct JobLease(Guid OwnerId, Guid JobId, Guid? Token);

/// <summary>The claimed job one attempt runs.</summary>
/// <param name="Id">The job's ID, the same for each of its attempts.</param>
/// <param name="ExecutionId">The ID shared by a job and any job the owner queues to retry it.</param>
/// <param name="Attempt">The attempt number, starting at 1.</param>
/// <param name="ConnectionAlias">The owner's connection the job runs on, or null when the kind covers the owner.</param>
/// <param name="Lease">The lease that fences this attempt's writes.</param>
public sealed record JobInfo(Guid Id, Guid ExecutionId, JobKind Kind, int Attempt, string? ConnectionAlias, JobLease Lease);

/// <summary>
/// The job's connection, resolved in the job user's scope. Each call binds the account from its current grant, so a
/// missing or reconnected account is seen when the handler reads it.
/// </summary>
public sealed class JobConnectionAccount
{
    private readonly ITayOsUser _user;

    internal JobConnectionAccount(string alias, ITayOsUser user)
    {
        Alias = alias;
        _user = user;
    }

    /// <summary>The owner-scoped connection alias.</summary>
    public string Alias { get; }

    /// <summary>The bound account, or null when the connection is missing or its provider is unavailable.</summary>
    /// <exception cref="ProviderDisabledException">The owner has not opted into the provider.</exception>
    public async Task<IConnectedAccount?> GetAsync(CancellationToken ct)
    {
        var account = await _user.ReadAccountAsync(Alias, ct);
        if (account is null && _user.Features.GetKeyed<AccountProviderUnavailable>(Alias)?.DisabledProviderName is { } provider)
            throw new ProviderDisabledException(provider);
        return account;
    }

    /// <summary>The bound account, and whether a readable grant's provider is no longer configured.</summary>
    public async Task<(IConnectedAccount? Account, bool ProviderUnavailable)> ResolveAsync(CancellationToken ct)
    {
        var account = await GetAsync(ct);
        return (account, account is null && _user.IsAccountProviderUnavailable(Alias));
    }
}

/// <summary>One claimed attempt of a job: the job, the user it runs as, and its connection.</summary>
public abstract class JobContext
{
    protected JobContext(JobInfo job, ITayOsUser user, JobConnection connection, int checkpoint, int progress, ILogger? log)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(user);
        if (job.Lease.OwnerId == Guid.Empty || user.Id != job.Lease.OwnerId)
        {
            throw new UnauthorizedAccessException("A job runs only as its own owner.");
        }

        Job = job;
        User = user;
        Connection = connection == JobConnection.None || job.ConnectionAlias is null
            ? null : new JobConnectionAccount(job.ConnectionAlias, user);
        Checkpoint = checkpoint;
        Progress = progress;
        Log = log ?? NullLogger.Instance;
    }

    public JobInfo Job { get; }

    /// <summary>The job's owner, bound in the job's user scope, with that user's features.</summary>
    public ITayOsUser User { get; }

    /// <summary>The job's connection, or null for kinds registered with <see cref="JobConnection.None"/>.</summary>
    public JobConnectionAccount? Connection { get; }

    /// <summary>
    /// Opens sync state for a job registered with <c>AddAccountSync</c>, using the revision of the grant bound for the
    /// provider call. Read the cursor before polling and save its replacement only after applying the returned data.
    /// </summary>
    public virtual Task<IAccountSyncRun> OpenAccountSyncAsync(Guid grantRevision, CancellationToken ct) =>
        throw new InvalidOperationException("This job does not support account sync state.");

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
        CancellationToken cancellationToken) => throw new NotSupportedException("This job does not support write receipts.");

    protected async Task ReportCoreAsync(int checkpoint, int progress, string message, JobResult partialResult,
        Func<JobContext, CancellationToken, Task<bool>> save, CancellationToken cancellationToken)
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

/// <summary>Reads the recent application-authored logs for one of a user's jobs. Read it from <c>user.JobLogs</c>.</summary>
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

/// <summary>Resolves the required job handler from the opened owner's scope.</summary>
public interface IJobHandlerResolver
{
    THandler Resolve<TPayload, THandler>() where THandler : IJobHandler<TPayload>;
}

internal sealed class JobHandlerResolver(IServiceProvider services) : IJobHandlerResolver
{
    public THandler Resolve<TPayload, THandler>() where THandler : IJobHandler<TPayload> =>
        services.GetRequiredService<THandler>();
}

/// <summary>
/// How the queue admits and the worker runs one job kind. Register it with
/// <see cref="TayOsJobBuilderExtensions.AddJob{TPayload, THandler}"/>.
/// </summary>
public sealed record JobRegistration
{
    private readonly Func<IJobHandlerResolver, string, JobContext, CancellationToken, Task<JobOutcome>> _run;

    private JobRegistration(JobKind kind, Type payloadType,
        Func<IJobHandlerResolver, string, JobContext, CancellationToken, Task<JobOutcome>> run)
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

    /// <summary>
    /// The admission error shown when a request for a kind registered with <see cref="JobConnection.None"/> names a
    /// connection, or null for the platform's message.
    /// </summary>
    public string? ConnectionNotUsedMessage { get; init; }

    /// <summary>What happens to the kind's jobs on a connection when its owner reconnects that account.</summary>
    public JobReconnect Reconnect { get; init; }

    /// <summary>The source and title shown with the kind's progress, or null to show the ones saved in its payload.</summary>
    public JobLabels? Labels { get; init; }

    /// <summary>
    /// Whether the Copilot sessions an attempt runs are recorded for the owner. Kinds that keep only their result, not
    /// their instructions, tool inputs or retrieved source text, turn this off.
    /// </summary>
    public bool RecordCopilotSessions { get; init; } = true;

    /// <summary>Adds the kind's own fields to its progress, or null when it has none.</summary>
    public JobProgressProjection? Progress { get; init; }

    /// <summary>The only input type this kind accepts on a dashboard request, or null if it takes none.</summary>
    public Type? RequestInputType { get; init; }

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

    /// <summary>
    /// Deserializes the payload and runs the handler. The resolver must belong to the scope of the user the
    /// context carries; the handler reads that user only from the context.
    /// </summary>
    public Task<JobOutcome> RunAsync(IJobHandlerResolver handlers, string payload, JobContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _run(handlers, payload, context, ct);
    }

    /// <summary>A registration whose handler is resolved as <typeparamref name="THandler"/>.</summary>
    public static JobRegistration For<TPayload, THandler>(JobKind kind, bool replaySafe = false)
        where TPayload : notnull where THandler : IJobHandler<TPayload> =>
        For<TPayload, THandler>(kind, replaySafe, null);

    internal static JobRegistration For<TPayload, THandler>(JobKind kind, bool replaySafe, Func<string, TPayload>? readPayload)
        where TPayload : notnull where THandler : IJobHandler<TPayload> =>
        new(kind, typeof(TPayload), (handlers, json, context, ct) =>
        {
            var payload = (readPayload is null ? JsonSerializer.Deserialize<TPayload>(json) : readPayload(json))
                ?? throw new JsonException($"Missing payload for {kind}.");
            return handlers.Resolve<TPayload, THandler>().RunAsync(payload, context, ct);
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
        /// <param name="labels">The source and title shown with the kind's progress, or null for the payload's.</param>
        /// <param name="recordCopilotSessions">Whether the Copilot sessions an attempt runs are recorded for the owner.</param>
        /// <param name="progress">Adds the kind's own fields to its progress.</param>
        /// <param name="connectionNotUsedMessage">
        /// The admission error when a request for an owner-wide kind names a connection, or null for the platform's.
        /// </param>
        /// <param name="requestInputType">The type accepted in <see cref="TabWorkRequest.Input"/>, if any.</param>
        /// <param name="readPayload">Reads the kind's saved payload when it needs compatibility with an older shape.</param>
        public ITayOsBuilder AddJob<TPayload, THandler>(JobKind kind, bool replaySafe = false, string? lane = null,
            JobCoalescing coalescing = JobCoalescing.None, Func<TabWorkRequest, string?>? idempotencyKey = null,
            JobConnection connection = JobConnection.Required, Func<TabWorkRequest, TPayload>? createPayload = null,
            JobReconnect reconnect = JobReconnect.Keep, JobLabels? labels = null, bool recordCopilotSessions = true,
            JobProgressProjection? progress = null, string? connectionNotUsedMessage = null,
            Type? requestInputType = null, Func<string, TPayload>? readPayload = null)
            where TPayload : notnull where THandler : class, IJobHandler<TPayload>
        {
            tayOs.Builder.Services.AddJob<TPayload, THandler>(kind, replaySafe, lane, coalescing, idempotencyKey, connection, createPayload,
                reconnect, labels, recordCopilotSessions, progress, connectionNotUsedMessage, requestInputType, readPayload);
            return tayOs;
        }
    }

    extension(IServiceCollection services)
    {
        /// <inheritdoc cref="AddJob{TPayload, THandler}(ITayOsBuilder, JobKind, bool, string?, JobCoalescing, Func{TabWorkRequest, string?}?, JobConnection, Func{TabWorkRequest, TPayload}?, JobReconnect, JobLabels?, bool, JobProgressProjection?, string?, Type?, Func{string, TPayload}?)"/>
        public IServiceCollection AddJob<TPayload, THandler>(JobKind kind, bool replaySafe = false, string? lane = null,
            JobCoalescing coalescing = JobCoalescing.None, Func<TabWorkRequest, string?>? idempotencyKey = null,
            JobConnection connection = JobConnection.Required, Func<TabWorkRequest, TPayload>? createPayload = null,
            JobReconnect reconnect = JobReconnect.Keep, JobLabels? labels = null, bool recordCopilotSessions = true,
            JobProgressProjection? progress = null, string? connectionNotUsedMessage = null,
            Type? requestInputType = null, Func<string, TPayload>? readPayload = null)
            where TPayload : notnull where THandler : class, IJobHandler<TPayload>
        {
            services.TryAddScoped<IJobHandlerResolver, JobHandlerResolver>();
            if (!typeof(THandler).IsAbstract)
            {
                services.TryAddScoped<THandler>();
            }
            if (!services.Any(service => !service.IsKeyedService && service.ImplementationInstance is JobRegistration job && job.Kind == kind))
            {
                var registration = JobRegistration.For<TPayload, THandler>(kind, replaySafe, readPayload) with
                {
                    Lane = lane, Coalescing = coalescing, IdempotencyKey = idempotencyKey, Connection = connection,
                    Reconnect = reconnect, Labels = labels, RecordCopilotSessions = recordCopilotSessions, Progress = progress,
                    ConnectionNotUsedMessage = connectionNotUsedMessage, RequestInputType = requestInputType
                };
                services.AddSingleton(createPayload is null ? registration : registration.WithPayload(createPayload));
            }
            return services;
        }
    }
}
