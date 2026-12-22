using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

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
    Task<IReadOnlyList<(TayOsUser User, string Alias)>> ListDueAsync(JobKind kind, DateTimeOffset dueBefore, CancellationToken ct);
}

internal interface INewsRefreshScheduleStore
{
    Task<IReadOnlyList<TayOsUser>> ListDueOwnersAsync(DateTimeOffset dueBefore, CancellationToken ct);
}

internal interface ITodayPaperScheduleOwners
{
    /// <summary>Owners whose enabled daily Today Paper schedule is due at <paramref name="now"/>.</summary>
    Task<IReadOnlyList<TayOsUser>> ListDueTodayPaperOwnersAsync(DateTimeOffset now, CancellationToken ct);
}

/// <summary>
/// Cross-owner job claims and scheduling reads. The worker must pick a job before it can bind an execution user.
/// Schedulers only list candidates; admission rechecks eligibility under the owner lock.
/// </summary>
internal sealed partial class PostgresJobSystemStore(IDbContextFactory<TayOsDbContext> contexts, IOptions<JobRunnerOptions> options,
    IOwnerChangePublisher changes, JobSignals signals, ProtectedCache cache, IEnumerable<IJobWriteReceiptPolicy>? receiptPolicies = null,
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
        var candidates = await db.Jobs.FromSql($"""
            SELECT j.* FROM jobs AS j
            WHERE ((j."Status" = 'Queued' AND j."AvailableAt" <= {now})
                   OR (j."Status" = 'Running' AND j."LeaseUntil" <= {now}))
              AND NOT EXISTS (
                  SELECT 1 FROM jobs AS earlier
                  WHERE earlier."OwnerId" = j."OwnerId" AND earlier."Lane" = j."Lane"
                    AND earlier."Sequence" < j."Sequence" AND earlier."Status" IN ('Queued', 'Running'))
            ORDER BY j."Sequence"
            LIMIT 1 FOR UPDATE OF j SKIP LOCKED
            """).IgnoreQueryFilters().ToListAsync(ct);
        if (candidates.SingleOrDefault() is not Job job)
        {
            return null;
        }

        db.SetOwner(job.OwnerId);
        job.UpdatedAt = now;
        if (job.CancelRequested || (job.Status == WorkItemStatus.Running && (!job.ReplaySafe || job.Attempts >= _options.MaxAttempts)))
        {
            job.Status = job.CancelRequested ? WorkItemStatus.Cancelled : WorkItemStatus.Failed;
            job.Message = job.CancelRequested ? "Cancelled."
                : job.ReplaySafe ? "The job lost its lease and exhausted its attempts."
                : "The outcome is unknown. Reconcile it or create a new preview before trying again.";
            job.Error = job.CancelRequested ? null : "lease_expired";
            job.CompletedAt = now;
            job.LeaseToken = null;
            job.LeaseUntil = null;
        }
        else
        {
            job.Status = WorkItemStatus.Running;
            job.Attempts++;
            job.StartedAt ??= now;
            job.LeaseUntil = now + _options.LeaseDuration;
            job.LeaseToken = Guid.NewGuid();
            job.Message = job.Attempts == 1 ? "Running." : $"Running attempt {job.Attempts}.";
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        var snapshot = job.ToSnapshot();
        return snapshot.Status == WorkItemStatus.Running
            ? snapshot with { ExecutionUser = TayOsUser.FromDatabaseOwner(snapshot.OwnerId) }
            : snapshot;
    }

    public async Task<IReadOnlyList<(TayOsUser User, string Alias)>> ListDueAsync(JobKind kind, DateTimeOffset dueBefore,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // This cross-owner read only identifies scheduling candidates; each job is queued and runs owner-scoped, and the
        // queue rechecks the connection under the owner's lock.
        var jobs = db.Jobs.IgnoreQueryFilters();
        var due = await db.ConnectedAccounts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => !jobs.Any(j => j.OwnerId == a.OwnerId && j.ConnectionAlias == a.ConnectionId && j.Kind == kind
                && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running || j.CreatedAt > dueBefore)))
            .Where(a => jobs.Where(j => j.OwnerId == a.OwnerId && j.ConnectionAlias == a.ConnectionId && j.Kind == kind)
                .OrderByDescending(j => j.Sequence).Select(j => (WorkItemStatus?)j.Status).FirstOrDefault() != WorkItemStatus.Reconnect)
            .Select(a => new { a.OwnerId, a.ConnectionId }).ToListAsync(ct);
        return due.Select(a => (TayOsUser.FromDatabaseOwner(a.OwnerId), a.ConnectionId)).ToList();
    }

    public async Task<IReadOnlyList<TayOsUser>> ListDueOwnersAsync(DateTimeOffset dueBefore, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // Only owner IDs cross scopes; the queue rechecks eligibility under the owner's lock.
        var coalescing = PostgresJobQueue.CoalescingJobs(db.Jobs.IgnoreQueryFilters(), NewsJobKinds.RefreshNews, dueBefore);
        var owners = await db.NewsSubscriptions.IgnoreQueryFilters().Where(feed => !feed.IsPaused && !feed.FeedSignInRequired)
            .Select(feed => feed.OwnerId).Union(db.NewsOpmlLists.IgnoreQueryFilters().Select(list => list.OwnerId)).Distinct()
            .Where(owner => !coalescing.Any(job => job.OwnerId == owner)).ToListAsync(ct);
        return owners.Select(TayOsUser.FromDatabaseOwner).ToArray();
    }

    public async Task<IReadOnlyList<TayOsUser>> ListDueTodayPaperOwnersAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // Only owner IDs cross scopes; each owner's schedule is reread and queued in that owner's scope.
        var owners = await db.TodayPaperSchedules.IgnoreQueryFilters().AsNoTracking()
            .Where(schedule => schedule.Enabled && schedule.NextDueUtc <= now)
            .Select(schedule => schedule.OwnerId).ToListAsync(ct);
        return owners.Select(TayOsUser.FromDatabaseOwner).ToArray();
    }
}

internal static class PostgresJobSystemStoreExtensions
{
    extension(IServiceCollection services)
    {
        internal IServiceCollection AddPostgresJobSystemStore()
        {
            services.TryAddScoped<PostgresJobSystemStore>(sp =>
            {
                sp.GetRequiredService<CurrentUserScope>().RequireSystem();
                return ActivatorUtilities.CreateInstance<PostgresJobSystemStore>(sp);
            });
            services.TryAddScoped<IJobClaimStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            services.TryAddScoped<IJobLeaseStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            services.TryAddScoped<IAccountSyncScheduleStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            services.TryAddScoped<INewsRefreshScheduleStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            services.TryAddScoped<ITodayPaperScheduleOwners>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
            return services;
        }
    }
}
