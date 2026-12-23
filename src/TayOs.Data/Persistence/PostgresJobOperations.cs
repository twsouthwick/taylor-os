using Microsoft.EntityFrameworkCore;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Data;

internal sealed class PostgresJobOperations : IJobDatabaseOperations
{
    internal static PostgresJobOperations Instance { get; } = new();

    public Task LockCapacityAsync(TayOsDbContextBase db, CancellationToken ct) =>
        // Serialize capacity checks with renewals so an uncommitted renewal cannot hide an occupied slot.
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('taylor-os:web-job-capacity', 0))", ct);

    public async Task<DateTimeOffset> ReadTimeAsync(TayOsDbContextBase db, CancellationToken ct) =>
        (await db.Database.SqlQuery<DateTimeOffset>($"""SELECT clock_timestamp() AS "Value" """).ToListAsync(ct)).Single();

    public async Task<TJob?> ClaimAsync<TJob>(TayOsDbContextBase db, DateTimeOffset now, int maxAttempts,
        TimeSpan leaseDuration, CancellationToken ct) where TJob : class, IOwnedEntity
    {
        // A delayed or locked lane head still blocks later work in that lane.
        var claimed = await db.Set<TJob>().FromSql($"""
            WITH candidate AS (
                SELECT j."Id" FROM jobs.jobs AS j
                WHERE ((j."Status" = 'Queued' AND j."AvailableAt" <= {now})
                       OR (j."Status" = 'Running' AND j."LeaseUntil" <= {now}))
                  AND NOT EXISTS (
                      SELECT 1 FROM jobs.jobs AS earlier
                      WHERE earlier."OwnerId" = j."OwnerId" AND earlier."Lane" = j."Lane"
                        AND earlier."Sequence" < j."Sequence" AND earlier."Status" IN ('Queued', 'Running'))
                ORDER BY j."Sequence"
                LIMIT 1 FOR UPDATE OF j SKIP LOCKED
            ),
            updated AS (
                UPDATE jobs.jobs AS j
                SET "UpdatedAt" = clock_timestamp(),
                    "Status" = CASE
                        WHEN j."CancelRequested" THEN 'Cancelled'
                        WHEN j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {maxAttempts}) THEN 'Failed'
                        ELSE 'Running'
                    END,
                    "Attempts" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {maxAttempts}))
                        THEN j."Attempts" ELSE j."Attempts" + 1
                    END,
                    "StartedAt" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {maxAttempts}))
                        THEN j."StartedAt" ELSE COALESCE(j."StartedAt", clock_timestamp())
                    END,
                    "LeaseUntil" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {maxAttempts}))
                        THEN NULL ELSE clock_timestamp() + {leaseDuration}
                    END,
                    "LeaseToken" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {maxAttempts}))
                        THEN NULL ELSE gen_random_uuid()
                    END,
                    "Message" = CASE
                        WHEN j."CancelRequested" THEN 'Cancelled.'
                        WHEN j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {maxAttempts})
                            THEN CASE WHEN j."ReplaySafe" THEN 'The job lost its lease and exhausted its attempts.'
                                      ELSE 'The outcome is unknown. Reconcile it or create a new preview before trying again.' END
                        WHEN j."Attempts" = 0 THEN 'Running.'
                        ELSE 'Running attempt ' || (j."Attempts" + 1)::text || '.'
                    END,
                    "Error" = CASE
                        WHEN j."CancelRequested" THEN NULL
                        WHEN j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {maxAttempts})
                            THEN 'lease_expired'
                        ELSE j."Error"
                    END,
                    "CompletedAt" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {maxAttempts}))
                        THEN clock_timestamp() ELSE NULL
                    END
                FROM candidate
                WHERE j."Id" = candidate."Id"
                RETURNING j.*
            )
            SELECT * FROM updated
            """).IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        return claimed.SingleOrDefault();
    }

    public async Task<bool> CancelAsync(TayOsDbContextBase db, Guid ownerId, Guid jobId, CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs.jobs
            SET "CancelRequested" = true, "UpdatedAt" = clock_timestamp(),
                "Status" = CASE WHEN "Status" = 'Queued' THEN 'Cancelled' ELSE "Status" END,
                "CompletedAt" = CASE WHEN "Status" = 'Queued' THEN clock_timestamp() ELSE NULL END,
                "Error" = CASE WHEN "Status" = 'Queued' THEN NULL ELSE "Error" END,
                "Message" = CASE WHEN "Status" = 'Queued' THEN 'Cancelled.' ELSE 'Cancellation requested.' END
            WHERE "OwnerId" = {ownerId} AND "Id" = {jobId} AND "Status" IN ('Queued', 'Running') AND NOT "CancelRequested"
            """, ct) != 0;

    public Task<bool> IsCancellationRequestedAsync(TayOsDbContextBase db, JobLease lease, CancellationToken ct) =>
        db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM jobs.jobs
                WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId}
                  AND "LeaseToken" = {lease.Token} AND "CancelRequested"
            ) AS "Value"
            """).SingleAsync(ct);

    public async Task<bool> RenewAsync(TayOsDbContextBase db, JobLease lease, TimeSpan duration, bool allowAfterCancellation,
        CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs.jobs SET "LeaseUntil" = clock_timestamp() + {duration}
            WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId} AND "Status" = 'Running'
              AND "LeaseToken" = {lease.Token} AND "LeaseUntil" > clock_timestamp()
              AND (NOT "CancelRequested" OR {allowAfterCancellation})
            """, ct) != 0;

    public async Task<bool> CheckpointAsync(TayOsDbContextBase db, JobLease lease, int checkpoint, int progress, string message,
        string sealedResult, bool allowAfterCancellation, CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs.jobs SET "Checkpoint" = {checkpoint}, "Progress" = {progress}, "Message" = {message},
                            "Result" = CAST({sealedResult} AS jsonb),
                            "UpdatedAt" = clock_timestamp()
            WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId} AND "Status" = 'Running'
              AND "LeaseToken" = {lease.Token} AND "LeaseUntil" > clock_timestamp()
              AND (NOT "CancelRequested" OR {allowAfterCancellation})
            """, ct) != 0;

    public async Task<(int Attempts, WorkItemStatus Status)?> FinishAsync(TayOsDbContextBase db, JobLease lease,
        WorkItemStatus status, string message, string? error, string? sealedResult, TimeSpan delay, bool requireCancellation,
        CancellationToken ct)
    {
        var finished = await db.Database.SqlQuery<FinishedAttempt>($"""
            UPDATE jobs.jobs
            SET "Status" = CASE WHEN "CancelRequested" THEN 'Cancelled' ELSE {status.ToString()} END,
                "Message" = CASE WHEN "CancelRequested" THEN 'Cancelled.' ELSE {message} END,
                "Error" = CASE WHEN "CancelRequested" THEN NULL ELSE {error} END,
                "Result" = CASE WHEN "CancelRequested" THEN "Result"
                           ELSE COALESCE(CAST({sealedResult} AS jsonb), "Result") END,
                "Progress" = CASE WHEN NOT "CancelRequested" AND {status == WorkItemStatus.Completed} THEN 100 ELSE "Progress" END,
                "UpdatedAt" = clock_timestamp(), "AvailableAt" = clock_timestamp() + {delay},
                "CompletedAt" = CASE WHEN NOT "CancelRequested" AND {status == WorkItemStatus.Queued} THEN NULL ELSE clock_timestamp() END,
                "LeaseToken" = NULL, "LeaseUntil" = NULL
            WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId} AND "Status" = 'Running'
              AND "LeaseToken" = {lease.Token} AND "LeaseUntil" > clock_timestamp()
              AND (NOT {requireCancellation} OR "CancelRequested")
            RETURNING "Attempts", "Status"
            """).ToListAsync(ct);
        return finished.SingleOrDefault() is { } attempt ? (attempt.Attempts, Enum.Parse<WorkItemStatus>(attempt.Status)) : null;
    }

    public async Task<JobLeaseState> LockLeaseAsync(TayOsDbContextBase db, JobLease lease, CancellationToken ct)
    {
        if (db.CurrentOwnerId != lease.OwnerId)
        {
            return JobLeaseState.Lost;
        }

        var rows = await db.Database.SqlQuery<bool>($"""
            SELECT "CancelRequested" AS "Value" FROM jobs.jobs
            WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId} AND "Status" = 'Running'
              AND "LeaseToken" = {lease.Token} AND "LeaseUntil" > clock_timestamp()
            FOR UPDATE
            """).ToListAsync(ct);
        return rows.Count == 0 ? JobLeaseState.Lost : rows[0] ? JobLeaseState.CancelRequested : JobLeaseState.Held;
    }

    public Task<bool> HoldsLeaseAsync(TayOsDbContextBase db, JobLease lease, CancellationToken ct) =>
        db.Database.SqlQuery<bool>($"""
            SELECT EXISTS(SELECT 1 FROM jobs.jobs WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId}
                AND "Status" = 'Running' AND "LeaseToken" = {lease.Token}
                AND "LeaseUntil" > clock_timestamp() AND NOT "CancelRequested") AS "Value"
            """).SingleAsync(ct);

    private sealed class FinishedAttempt
    {
        public int Attempts { get; set; }
        public string Status { get; set; } = null!;
    }
}
