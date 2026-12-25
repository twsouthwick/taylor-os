using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>The queue calls this kind's policy inside its owner transaction before enqueueing a job.</summary>
public interface IJobAdmissionPolicy
{
    JobKind Kind { get; }

    Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct);

    /// <summary>Checks a repeated request before the queue acknowledges it as the existing job.</summary>
    void ValidateExisting(TabWorkRequest request, string payload) { }

    /// <summary>
    /// Checks a repeated request against the job it repeats, in the queue's owner transaction, before the queue
    /// acknowledges it. The default calls <see cref="ValidateExisting"/>.
    /// </summary>
    Task ValidateExistingAsync(TabWorkRequest request, JobState existing, TayOsDbContextBase db, CancellationToken ct)
    {
        ValidateExisting(request, existing.Payload);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs after the queue adds the new job <paramref name="jobId"/>, in the same owner transaction, so a module can bind
    /// its own rows to it. Throwing rejects the request and nothing is queued.
    /// </summary>
    Task OnQueuedAsync(TabWorkRequest request, Guid jobId, TayOsDbContextBase db, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>An optional admission-policy capability for explicit retries, checked under the queue's owner lock.</summary>
public interface IJobRetryPolicy
{
    Task<bool> CanRetryAsync(Guid originalJobId, TayOsDbContextBase db, CancellationToken ct);
}

/// <summary>
/// The admitted connection, optional progress to display before the job starts, and optionally the JSON payload to save
/// instead of the kind's registered one.
/// </summary>
public sealed record JobAdmissionDecision(string? ConnectionAlias, JobResult? InitialResult = null)
{
    /// <summary>The JSON payload to save for the job, or null for the kind's registered payload.</summary>
    public string? Payload { get; init; }

    /// <summary>Immutable JSON input saved under Data Protection, separate from the dispatch payload and result.</summary>
    public string? ProtectedInput { get; init; }
}

/// <summary>One job as a module sees it: its identity, kind, connection, status and its protected result.</summary>
public sealed class JobState
{
    public Guid Id { get; init; }
    public Guid OwnerId { get; init; }
    public Guid ExecutionId { get; init; }
    public long Sequence { get; init; }
    public int Attempts { get; init; }
    public JobKind Kind { get; init; }
    public string? ConnectionAlias { get; init; }
    public WorkItemStatus Status { get; init; }
    public string Payload { get; init; } = "";
    /// <summary>The protected JSON input, if this job kind saved one.</summary>
    public string? ProtectedInput { get; init; }
    public string Message { get; init; } = "";
    public string? Error { get; init; }
    public bool CancelRequested { get; init; }
    /// <summary>The protected result. Read it with <see cref="IJobStateStore.TryReadResult"/>.</summary>
    public string? Result { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

public sealed record JobSourceStatus(string? ConnectionAlias, WorkItemStatus Status);

/// <summary>Whether a running attempt still holds its lease, and whether its owner asked to cancel it.</summary>
public enum JobLeaseState { Lost, Held, CancelRequested }

/// <summary>Owner-scoped job state available to modules within their own database operation.</summary>
public interface IJobStateStore
{
    /// <summary>
    /// Locks the attempt's job row in the caller's transaction, so the caller's writes commit only while the attempt holds
    /// its lease. A newer attempt can't claim the job until they commit.
    /// </summary>
    Task<JobLeaseState> LockLeaseAsync(TayOsDbContextBase db, JobLease lease, CancellationToken ct);

    Task<bool> IsCompletedAsync(TayOsDbContextBase db, Guid id, JobKind kind, string alias, CancellationToken ct);

    /// <summary>
    /// Checks the running attempt against database time. For a local commit, lock the job row in the
    /// caller's transaction. Before a provider write, do not lock the row: the worker needs to record progress.
    /// </summary>
    Task<bool> HoldsLeaseAsync(TayOsDbContextBase db, JobLease lease, bool lockForCommit, CancellationToken ct);

    Task<DateTimeOffset> DatabaseTimeAsync(TayOsDbContextBase db, CancellationToken ct);

    /// <summary>
    /// The jobs visible on <paramref name="db"/>: the owner's jobs, or every owner's on a system context. The query joins
    /// the caller's transaction and composes with other queries on the same context.
    /// </summary>
    IQueryable<JobState> Query(TayOsDbContextBase db);

    Task<JobState?> ReadLatestAsync(JobKind kind, WorkItemStatus? status, CancellationToken ct);

    Task<IReadOnlyList<JobSourceStatus>> ReadLatestTerminalStatusesAsync(JobKind kind, CancellationToken ct);

    /// <summary>Reads a job's protected result. Returns false when it can't be read, for example after a key change.</summary>
    bool TryReadResult(JobState job, out JobResult? result);

    /// <summary>Reads the protected JSON input saved for this owner-scoped job.</summary>
    bool TryReadInput(JobState job, out string? input);

    /// <summary>Replaces the owner's job's result in the caller's transaction. Returns false when there's no such job.</summary>
    Task<bool> SetResultAsync(TayOsDbContextBase db, Guid jobId, JobResult result, CancellationToken ct);
}

public static class JobStateUserExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>The user's job state, including the user's latest jobs of a kind, added by the Jobs module.</summary>
        public IJobStateStore JobStates => user.Features.Get<IJobStateStore>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with jobs.");

        /// <summary>The recent application-authored logs of the user's jobs, added by the Jobs module.</summary>
        public IJobLogReader JobLogs => user.Features.Get<IJobLogReader>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with jobs.");
    }
}

/// <summary>Owns lifecycle operations for the job tables, called by platform persistence within its active transaction.</summary>
public interface IJobLifecycleStore
{
    Task OnAccountReconnectedAsync(TayOsDbContextBase db, string alias, IEnumerable<JobRegistration> registrations,
        CancellationToken ct);

    Task PruneAsync(TayOsDbContextBase db, DateTimeOffset jobCutoff, CancellationToken ct);
}

/// <summary>Recognizes temporary failures from the active database provider.</summary>
public interface ITransientFailureDetector
{
    bool IsTransient(Exception? exception);
}

/// <summary>
/// Told when the platform records an owner's account reconnect, inside the same owner transaction, so a module can drop
/// state tied to the old grant. Register with <c>TryAddEnumerable</c>.
/// </summary>
public interface IAccountReconnectObserver
{
    Task OnReconnectedAsync(TayOsDbContextBase db, string alias, CancellationToken ct);
}

/// <summary>
/// Told before the platform removes an owner's account connection, inside the same owner transaction, so a module can
/// delete state that may hold the connection's data but isn't tied to it by a foreign key. Register with
/// <c>TryAddEnumerable</c>.
/// </summary>
public interface IAccountRemovalObserver
{
    Task OnRemovingAsync(TayOsDbContextBase db, string alias, CancellationToken ct);
}

/// <summary>
/// Told when a job attempt finishes, in the same system transaction that records the job's final state, so a module can
/// close state tied to that attempt. <c>status</c> is the state the job was saved in. Register with
/// <c>TryAddEnumerable</c>.
/// </summary>
public interface IJobAttemptObserver
{
    Task OnAttemptFinishedAsync(TayOsDbContextBase db, Guid ownerId, Guid jobId, int attempt, WorkItemStatus status,
        CancellationToken ct);
}

/// <summary>
/// Told after the platform commits a completed job, so a module can wake its own schedulers. Runs on the worker; keep it
/// short and don't throw. Register with <c>TryAddEnumerable</c>.
/// </summary>
public interface IJobCompletionObserver
{
    void OnCompleted(Guid ownerId, JobKind kind, string? connectionAlias);
}

/// <summary>Declares a kind whose running attempt may record a provider write receipt after cancellation.</summary>
public interface IJobWriteReceiptPolicy
{
    JobKind Kind { get; }
}
