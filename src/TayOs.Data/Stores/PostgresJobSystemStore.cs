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

internal interface IInboxSyncScheduleStore
{
    Task<IReadOnlyList<(Guid OwnerId, string Alias)>> ListDueAsync(DateTimeOffset dueBefore, CancellationToken ct);

    Task<IReadOnlyList<(Guid OwnerId, string Alias)>> ListPendingTriageAsync(CancellationToken ct);

    /// <summary>
    /// Connections with calendar access that have never refreshed their calendars and have no calendar refresh
    /// job yet, so connecting an account starts its first calendar sync without a separate step.
    /// </summary>
    Task<IReadOnlyList<(Guid OwnerId, string Alias, Guid Revision)>> ListFirstCalendarSyncsAsync(CancellationToken ct);
}

internal interface INewsRefreshScheduleStore
{
    Task<List<Guid>> ListDueOwnersAsync(DateTimeOffset dueBefore, CancellationToken ct);
}

/// <summary>
/// Cross-owner job claims and scheduling reads. The worker must pick a job before it can bind an execution user.
/// Schedulers only list candidates; admission rechecks eligibility under the owner lock.
/// </summary>
internal sealed class PostgresJobSystemStore(IDbContextFactory<TayOsDbContext> contexts, IOptions<JobRunnerOptions> options,
    IOwnerChangePublisher changes) : IJobClaimStore, IInboxSyncScheduleStore, INewsRefreshScheduleStore
{
    private readonly JobRunnerOptions _options = options.Value;

    internal static void Register(IServiceCollection services)
    {
        services.TryAddScoped<PostgresJobSystemStore>(sp =>
        {
            sp.GetRequiredService<CurrentUserScope>().RequireSystem();
            return ActivatorUtilities.CreateInstance<PostgresJobSystemStore>(sp);
        });
        services.TryAddScoped<IJobClaimStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
        services.TryAddScoped<IInboxSyncScheduleStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
        services.TryAddScoped<INewsRefreshScheduleStore>(sp => sp.GetRequiredService<PostgresJobSystemStore>());
    }

    public async Task<JobSnapshot?> ClaimAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await PostgresJobQueue.LockCapacityAsync(db, ct);
        var now = await PostgresJobQueue.DatabaseTimeAsync(db, ct);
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
            ? snapshot with { ExecutionUser = TayOsUser.FromClaimedJob(snapshot.OwnerId) }
            : snapshot;
    }

    public async Task<IReadOnlyList<(Guid OwnerId, string Alias)>> ListDueAsync(DateTimeOffset dueBefore, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // This cross-owner read only identifies scheduling candidates; each job runs owner-scoped.
        var due = await db.ConnectedAccounts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0)
            .Where(a => !db.InboxSyncStates.IgnoreQueryFilters().Any(s => s.OwnerId == a.OwnerId && s.MailboxAlias == a.ConnectionId
                && (s.Status == InboxSyncStatus.Reconnect || s.LastAttemptAtUtc > dueBefore)))
            .Where(a => !db.Jobs.IgnoreQueryFilters().Any(j => j.OwnerId == a.OwnerId && j.ConnectionAlias == a.ConnectionId
                && j.Kind == JobKind.SyncInbox && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running)))
            .Select(a => new { a.OwnerId, a.ConnectionId }).ToListAsync(ct);
        return due.Select(a => (a.OwnerId, a.ConnectionId)).ToList();
    }

    public async Task<IReadOnlyList<(Guid OwnerId, string Alias)>> ListPendingTriageAsync(CancellationToken ct)
    {
        // Only schedule identifiers cross scopes; admission rechecks consent under the owner lock.
        await using var db = await contexts.CreateDbContextAsync(ct);
        var candidates = await InboxTriageStore.Due(db.InboxTriageStates.IgnoreQueryFilters(), db.InboxSyncStates.IgnoreQueryFilters(),
                db.ConnectedAccounts.IgnoreQueryFilters(), db.Jobs.IgnoreQueryFilters())
            .Select(s => new { s.OwnerId, s.MailboxAlias }).ToArrayAsync(ct);
        return candidates.Select(s => (s.OwnerId, s.MailboxAlias)).ToArray();
    }

    public async Task<IReadOnlyList<(Guid OwnerId, string Alias, Guid Revision)>> ListFirstCalendarSyncsAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // Like ListDueAsync, this cross-owner read only identifies candidates; the queue rechecks ownership, access and
        // eligibility under the owner's lock.
        var candidates = await db.ConnectedAccounts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => (a.Capabilities & ConnectedAccountCapabilities.Calendar) != 0 && a.CalendarSyncedAt == null)
            .Where(a => !db.Jobs.IgnoreQueryFilters().Any(j => j.OwnerId == a.OwnerId && j.ConnectionAlias == a.ConnectionId
                && j.Kind == JobKind.SyncCalendar && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running)))
            .Select(a => new { a.OwnerId, a.ConnectionId, a.Revision }).ToListAsync(ct);
        if (candidates.Count == 0)
        {
            return [];
        }

        // Each grant revision gets one attempt, so an attempt that ended in Reconnect doesn't block the renewed grant.
        var keys = candidates.Select(a => JobAdmission.RequestKey(JobAdmission.FirstCalendarSyncRequestId(a.ConnectionId, a.Revision))).ToList();
        var attempted = (await db.Jobs.IgnoreQueryFilters().Where(j => keys.Contains(j.IdempotencyKey)).Select(j => j.IdempotencyKey)
            .Concat(db.JobRequestAliases.IgnoreQueryFilters().Where(a => keys.Contains(a.IdempotencyKey)).Select(a => a.IdempotencyKey))
            .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        return candidates.Where(a => !attempted.Contains(JobAdmission.RequestKey(JobAdmission.FirstCalendarSyncRequestId(a.ConnectionId, a.Revision))))
            .Select(a => (a.OwnerId, a.ConnectionId, a.Revision)).ToList();
    }

    public async Task<List<Guid>> ListDueOwnersAsync(DateTimeOffset dueBefore, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // Only owner IDs cross scopes; the queue rechecks eligibility under the owner's lock.
        var coalescing = PostgresJobQueue.CoalescingNewsJobs(db.Jobs.IgnoreQueryFilters(), dueBefore);
        return await db.NewsSubscriptions.IgnoreQueryFilters().Where(feed => !feed.IsPaused && !feed.FeedSignInRequired)
            .Select(feed => feed.OwnerId).Union(db.NewsOpmlLists.IgnoreQueryFilters().Select(list => list.OwnerId)).Distinct()
            .Where(owner => !coalescing.Any(job => job.OwnerId == owner)).ToListAsync(ct);
    }
}
