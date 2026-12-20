using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>The queue calls this kind's policy inside its owner transaction before enqueueing a job.</summary>
public interface IJobAdmissionPolicy
{
    JobKind Kind { get; }

    Task<JobAdmissionDecision> AdmitAsync(TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct);

    /// <summary>Checks a repeated request before the queue acknowledges it as the existing job.</summary>
    void ValidateExisting(TabWorkRequest request, string payload) { }
}

/// <summary>The admitted connection and optional progress to display before the job starts.</summary>
public sealed record JobAdmissionDecision(string? ConnectionAlias, JobResult? InitialResult = null);

/// <summary>Owner-scoped job state available to modules within their own database operation.</summary>
public interface IJobStateStore
{
    Task<bool> IsCompletedAsync(TayOsDbContextBase db, Guid id, JobKind kind, string alias, CancellationToken ct);

    /// <summary>
    /// Checks the running attempt against database time. For a local commit, lock the job row in the
    /// caller's transaction. Before a provider write, do not lock the row: the worker needs to record progress.
    /// </summary>
    Task<bool> HoldsLeaseAsync(TayOsDbContextBase db, JobLease lease, bool lockForCommit, CancellationToken ct);

    Task<DateTimeOffset> DatabaseTimeAsync(TayOsDbContextBase db, CancellationToken ct);
}

/// <summary>Declares a kind whose running attempt may record a provider write receipt after cancellation.</summary>
public interface IJobWriteReceiptPolicy
{
    JobKind Kind { get; }
}
