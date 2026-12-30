namespace TayOs.Tasks;

/// <summary>
/// The job attempt that must still hold its lease when a Tasks change is saved or sent.
/// The owner identifies the lease to check; it does not select whose store is written.
/// </summary>
public sealed record TaskJobFence(Guid OwnerId, Guid JobId, Guid? LeaseToken);

public enum TaskFenceResult { Saved, LeaseLost, AccessLost, SourceChanged }

/// <summary>An owner's connection with Tasks read access.</summary>
public sealed record TaskAccount(string Alias, string DisplayName, Guid Revision, bool HasWriteGrant);

/// <summary>
/// A source's saved marker. <see cref="Generation"/> changes on every refresh, write checkpoint, receipt and reconnect, so a
/// matching generation means nothing else changed the source since it was read.
/// </summary>
public sealed record TaskSourceState(Guid Revision, Guid Generation, TaskSourceStatus Status, DateTimeOffset? LastGoodAt);

/// <summary>A source's saved status and lists for one grant revision, with the lists ordered by ID.</summary>
public sealed record TaskStoredSource(TaskSourceStatus Status, DateTimeOffset? LastGoodAt, IReadOnlyList<TaskListSnapshot> Lists);

/// <summary>What a write reads before it contacts the provider: the grant, the saved source, and the target list and task.</summary>
/// <param name="CanWrite">Whether the connection still has Tasks write access at the write's revision.</param>
public sealed record TaskWriteTarget(bool CanWrite, TaskSourceState? Source, bool ListExists, TaskItem? Item);

/// <summary>The result of a refresh's start. <see cref="Source"/> is the saved marker, already advanced past an unconfirmed write.</summary>
public sealed record TaskRefreshStart(TaskFenceResult Result, Guid Revision, TaskSourceState? Source);

/// <summary>A refresh's outcome. <see cref="Lists"/> replaces every saved list when present.</summary>
public sealed record TaskRefreshRecord(TaskSourceStatus Status, IReadOnlyList<TaskListSnapshot>? Lists, DateTimeOffset? RefreshedAt);

/// <summary>The source's status and marker after the provider answered, and the task it confirmed, if any.</summary>
public sealed record TaskWriteReceipt(TaskSourceStatus Status, Guid Generation, TaskItem? Confirmed);

/// <summary>
/// The owner lock held while a task change is sent to its provider. Dispose it after the provider answers; nothing is saved
/// unless <see cref="SaveReceiptAsync"/> succeeds.
/// </summary>
public interface ITaskWriteHold : IAsyncDisposable
{
    /// <summary>
    /// <see cref="TaskFenceResult.SourceChanged"/> when another refresh or write replaced the attempt's marker,
    /// <see cref="TaskFenceResult.AccessLost"/> when the grant lost Tasks write access, and otherwise <see cref="TaskFenceResult.Saved"/>.
    /// </summary>
    TaskFenceResult Result { get; }

    /// <summary>Checks the attempt's lease without locking its row, so the worker can still record progress.</summary>
    Task<bool> HoldsLeaseAsync(TaskJobFence fence, CancellationToken ct);

    /// <summary>Saves the receipt and commits. Returns false, saving nothing, when it couldn't be saved.</summary>
    Task<bool> SaveReceiptAsync(TaskWriteReceipt receipt, CancellationToken ct);
}

/// <summary>
/// Saved Tasks sources, lists and markers for the current owner. It checks fences under the owner lock and saves; it never
/// contacts a provider or decides a change's outcome.
/// </summary>
public interface ITaskMutationStore
{
    /// <summary>The owner's connections with Tasks read access, by alias.</summary>
    Task<IReadOnlyList<TaskAccount>> ReadAccountsAsync(CancellationToken ct);

    /// <summary>
    /// The saved source for the grant revision, or <see cref="TaskSourceStatus.NotRefreshed"/> with no lists when nothing is
    /// saved for it. Returns null when the connection no longer has Tasks read access at that revision.
    /// </summary>
    Task<TaskStoredSource?> ReadSourceAsync(string alias, Guid revision, CancellationToken ct);

    /// <summary>The grant, saved source, list and task a write targets.</summary>
    Task<TaskWriteTarget> ReadWriteTargetAsync(TaskSourceKey source, TaskListKey list, string? taskId, CancellationToken ct);

    /// <summary>The change saved with the owner's queued task write job, or null when it can't be read.</summary>
    Task<TaskWriteRequest?> ReadQueuedWriteAsync(Guid jobId, CancellationToken ct);

    /// <summary>
    /// Starts a refresh under the owner lock. When an unconfirmed write is saved for the current revision, it checks the lease
    /// and advances the marker, so a write that hasn't started sending can't run behind the read.
    /// </summary>
    Task<TaskRefreshStart> BeginRefreshAsync(string alias, TaskJobFence fence, CancellationToken ct);

    /// <summary>
    /// Records a refresh while the attempt holds its lease and the grant revision and marker are unchanged. A new revision
    /// first clears the previous grant's lists.
    /// </summary>
    Task<TaskFenceResult> RecordRefreshAsync(TaskSourceKey source, Guid? generation, TaskRefreshRecord record, TaskJobFence fence,
        CancellationToken ct);

    /// <summary>
    /// Hides the source's lists and marks it for reconnecting, unless its revision or marker changed. Returns whether it saved.
    /// </summary>
    Task<bool> MarkReconnectAsync(TaskSourceKey source, Guid? generation);

    /// <summary>
    /// Marks the source's outcome unconfirmed with the attempt's marker before a write is sent, while the grant allows writes,
    /// the revision and marker are unchanged and the attempt, if any, holds its lease.
    /// </summary>
    Task<TaskFenceResult> CheckpointAsync(TaskSourceKey source, Guid generation, Guid attempt, TaskJobFence? fence,
        CancellationToken ct);

    /// <summary>Locks the owner and checks the attempt's marker and grant before a write is sent.</summary>
    Task<ITaskWriteHold> HoldSendAsync(TaskSourceKey source, Guid attempt, CancellationToken ct);

    /// <summary>
    /// Replaces one list's tasks after a write, unless the receipt's marker or the grant revision changed. Returns whether it saved.
    /// </summary>
    Task<bool> ReplaceListAsync(TaskSourceKey source, TaskListKey list, IReadOnlyList<TaskItem> items, Guid receipt,
        CancellationToken ct);
}
