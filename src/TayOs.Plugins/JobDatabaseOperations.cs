using TayOs.Models;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>Database-specific job operations. They use the caller's context and transaction without committing it.</summary>
public interface IJobDatabaseOperations
{
    Task LockCapacityAsync(TayOsDbContextBase db, CancellationToken ct);
    Task<DateTimeOffset> ReadTimeAsync(TayOsDbContextBase db, CancellationToken ct);

    /// <summary>Claims the next eligible job and returns it as the module's mapped job entity.</summary>
    Task<TJob?> ClaimAsync<TJob>(TayOsDbContextBase db, DateTimeOffset now, int maxAttempts,
        TimeSpan leaseDuration, CancellationToken ct) where TJob : class, IOwnedEntity;

    Task<bool> CancelAsync(TayOsDbContextBase db, Guid ownerId, Guid jobId, CancellationToken ct);
    Task<bool> IsCancellationRequestedAsync(TayOsDbContextBase db, JobLease lease, CancellationToken ct);
    Task<bool> RenewAsync(TayOsDbContextBase db, JobLease lease, TimeSpan duration, bool allowAfterCancellation,
        CancellationToken ct);
    Task<JobLeaseState> LockLeaseAsync(TayOsDbContextBase db, JobLease lease, CancellationToken ct);
    Task<bool> HoldsLeaseAsync(TayOsDbContextBase db, JobLease lease, CancellationToken ct);
    Task<bool> CheckpointAsync(TayOsDbContextBase db, JobLease lease, int checkpoint, int progress, string message,
        string sealedResult, bool allowAfterCancellation, CancellationToken ct);
    Task<(int Attempts, WorkItemStatus Status)?> FinishAsync(TayOsDbContextBase db, JobLease lease, WorkItemStatus status,
        string message, string? error, string? sealedResult, TimeSpan delay, bool requireCancellation, CancellationToken ct);
}
