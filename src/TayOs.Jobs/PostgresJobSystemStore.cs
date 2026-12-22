using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

internal interface IJobClaimStore
{
    Task<JobSnapshot?> ClaimAsync(CancellationToken ct);
}

internal interface IJobLeaseStore
{
    Task<bool> RenewAsync(JobSnapshot job, CancellationToken ct);
    Task<bool> IsCancellationRequestedAsync(JobSnapshot job, CancellationToken ct);
    Task<bool> CheckpointAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct);
    bool PreservesWriteReceipts(JobKind kind);
    Task<bool> CheckpointWriteReceiptAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct);
    Task<bool> FinishAsync(JobSnapshot job, WorkItemStatus status, string message, string? error,
        JobResult? result, TimeSpan delay, CancellationToken ct, bool requireCancellation = false);
    JobResult? ReadResult(JobSnapshot job);
}

internal interface IAccountSyncScheduleStore
{
    /// <summary>
    /// Every owner's connections that are due a <paramref name="kind"/> job: none is queued or running, none was queued
    /// after <paramref name="dueBefore"/>, and the latest didn't end asking for a reconnect. The caller still checks that
    /// each account has the schedule's feature, in its owner's scope.
    /// </summary>
    Task<IReadOnlyList<(Guid OwnerId, string Alias)>> ListDueAsync(JobKind kind, DateTimeOffset dueBefore, CancellationToken ct);
}

/// <summary>
/// Cross-owner job claims and scheduling reads. The worker must pick a job before it can bind an execution user.
/// Schedulers only list candidates; admission rechecks eligibility under the owner lock.
/// </summary>
internal sealed partial class PostgresJobSystemStore(ISystemDbContextFactory contexts, IOptions<JobRunnerOptions> options,
    IOwnerChangePublisher changes, JobSignals signals, ProtectedJobData cache, IEnumerable<IJobWriteReceiptPolicy>? receiptPolicies = null,
    IEnumerable<IJobCompletionObserver>? completionObservers = null)
    : IJobClaimStore, IJobLeaseStore, IAccountSyncScheduleStore, INewsRefreshScheduleStore, ITodayPaperScheduleOwners
{
    private readonly JobRunnerOptions _options = options.Value;
    private readonly HashSet<JobKind> _receiptKinds = (receiptPolicies ?? []).Select(policy => policy.Kind).ToHashSet();

    public async Task<JobSnapshot?> ClaimAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockCapacityAsync(db, ct);
        var now = await DatabaseTimeAsync(db, ct);
        if (await db.Jobs.IgnoreQueryFilters().CountAsync(j => j.Status == WorkItemStatus.Running && j.LeaseUntil > now, ct)
            >= _options.MaxConcurrency)
        {
            return null;
        }

        // A delayed or locked lane head still blocks later work in that lane.
        var claimed = await db.Jobs.FromSql($"""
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
                        WHEN j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {_options.MaxAttempts}) THEN 'Failed'
                        ELSE 'Running'
                    END,
                    "Attempts" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {_options.MaxAttempts}))
                        THEN j."Attempts" ELSE j."Attempts" + 1
                    END,
                    "StartedAt" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {_options.MaxAttempts}))
                        THEN j."StartedAt" ELSE COALESCE(j."StartedAt", clock_timestamp())
                    END,
                    "LeaseUntil" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {_options.MaxAttempts}))
                        THEN NULL ELSE clock_timestamp() + {_options.LeaseDuration}
                    END,
                    "LeaseToken" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {_options.MaxAttempts}))
                        THEN NULL ELSE gen_random_uuid()
                    END,
                    "Message" = CASE
                        WHEN j."CancelRequested" THEN 'Cancelled.'
                        WHEN j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {_options.MaxAttempts})
                            THEN CASE WHEN j."ReplaySafe" THEN 'The job lost its lease and exhausted its attempts.'
                                      ELSE 'The outcome is unknown. Reconcile it or create a new preview before trying again.' END
                        WHEN j."Attempts" = 0 THEN 'Running.'
                        ELSE 'Running attempt ' || (j."Attempts" + 1)::text || '.'
                    END,
                    "Error" = CASE
                        WHEN j."CancelRequested" THEN NULL
                        WHEN j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {_options.MaxAttempts})
                            THEN 'lease_expired'
                        ELSE j."Error"
                    END,
                    "CompletedAt" = CASE
                        WHEN j."CancelRequested" OR (j."Status" = 'Running' AND (NOT j."ReplaySafe" OR j."Attempts" >= {_options.MaxAttempts}))
                        THEN clock_timestamp() ELSE NULL
                    END
                FROM candidate
                WHERE j."Id" = candidate."Id"
                RETURNING j.*
            )
            SELECT * FROM updated
            """).IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        if (claimed.SingleOrDefault() is not Job job)
        {
            return null;
        }

        await transaction.CommitAsync(ct);
        changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        var snapshot = job.ToSnapshot();
        return snapshot;
    }

    public async Task<IReadOnlyList<(Guid OwnerId, string Alias)>> ListDueAsync(JobKind kind, DateTimeOffset dueBefore,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // This cross-owner read only identifies scheduling candidates; each job is queued and runs owner-scoped, and the
        // queue rechecks the connection under the owner's lock.
        var jobs = db.Jobs.IgnoreQueryFilters();
        var due = await db.Set<AccountConnection>().IgnoreQueryFilters().AsNoTracking()
            .Where(a => !jobs.Any(j => j.OwnerId == a.OwnerId && j.ConnectionAlias == a.Alias && j.Kind == kind
                && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running || j.CreatedAt > dueBefore)))
            .Where(a => jobs.Where(j => j.OwnerId == a.OwnerId && j.ConnectionAlias == a.Alias && j.Kind == kind)
                .OrderByDescending(j => j.Sequence).Select(j => (WorkItemStatus?)j.Status).FirstOrDefault() != WorkItemStatus.Reconnect)
            .Select(a => new { a.OwnerId, a.Alias }).ToListAsync(ct);
        return due.Select(a => (a.OwnerId, a.Alias)).ToList();
    }

    public async Task<IReadOnlyList<Guid>> ListDueOwnersAsync(DateTimeOffset dueBefore, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // Only owner IDs cross scopes; the queue rechecks eligibility under the owner's lock.
        var owners = await db.Database.SqlQuery<Guid>($"""
            SELECT DISTINCT candidate."OwnerId" AS "Value"
            FROM (
                SELECT "OwnerId" FROM news_subscriptions
                WHERE NOT "IsPaused" AND NOT "FeedSignInRequired"
                UNION
                SELECT "OwnerId" FROM news_opml_lists
            ) AS candidate
            WHERE NOT EXISTS (
                SELECT 1 FROM jobs.jobs AS job
                WHERE job."OwnerId" = candidate."OwnerId" AND job."Kind" = {NewsJobKinds.RefreshNews.Name}
                  AND (job."Status" IN ('Queued', 'Running') OR job."UpdatedAt" > {dueBefore})
            )
            """).ToListAsync(ct);
        return owners;
    }

    public async Task<IReadOnlyList<Guid>> ListDueTodayPaperOwnersAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // Only owner IDs cross scopes; each owner's schedule is reread and queued in that owner's scope.
        var owners = await db.Database.SqlQuery<Guid>($"""
            SELECT DISTINCT "OwnerId" AS "Value" FROM today_paper_schedules
            WHERE "Enabled" AND "NextDueUtc" <= {now}
            """).ToListAsync(ct);
        return owners;
    }
}

internal static class PostgresJobSystemStoreExtensions
{
    extension(IServiceCollection services)
    {
        internal IServiceCollection AddPostgresJobSystemStore()
        {
            services.TryAddScoped<PostgresJobSystemStore>();
            services.TryAddScoped<IJobClaimStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            services.TryAddScoped<IJobLeaseStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            services.TryAddScoped<IAccountSyncScheduleStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            services.TryAddScoped<INewsRefreshScheduleStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            services.TryAddScoped<ITodayPaperScheduleOwners>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            return services;
        }
    }
}
