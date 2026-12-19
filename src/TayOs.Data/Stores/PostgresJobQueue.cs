using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Services;

internal sealed class JobRunnerOptions
{
    public int MaxConcurrency { get; set; } = 1;
    public int MaxAttempts { get; set; } = 3;
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);
}

internal interface IJobQueue
{
    Task<JobSnapshot> EnqueueAsync(Guid ownerId, TabWorkRequest request, bool replaySafe, CancellationToken ct);
    Task<IReadOnlyList<JobSnapshot>> ListAsync(Guid ownerId, CancellationToken ct);
    Task<JobSnapshot?> GetAsync(Guid ownerId, Guid id, CancellationToken ct);
    Task<JobSnapshot?> RetryAsync(Guid ownerId, Guid id, CancellationToken ct);
    Task<bool> CancelAsync(Guid ownerId, Guid id, CancellationToken ct);
    Task<JobSnapshot?> ClaimAsync(CancellationToken ct);
    Task<bool> RenewAsync(JobSnapshot job, CancellationToken ct);
    Task<bool> CheckpointAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct);
    Task<bool> CheckpointCalendarReceiptAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct) =>
        CheckpointAsync(job, checkpoint, progress, message, result, ct);
    Task<bool> FinishAsync(JobSnapshot job, WorkItemStatus status, string message, string? error,
        JobResult? result, TimeSpan delay, CancellationToken ct, bool requireCancellation = false);
    JobResult? ReadResult(JobSnapshot job);
    bool TryReadResult(JobSnapshot job, out JobResult? result);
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
/// The durable, owner-scoped job queue. This file admits work: under the owner lock, enqueue and retry check the request
/// (<see cref="JobAdmission"/> for rules that need no data), coalesce it with active work, and record an idempotency key
/// or request alias so a replayed request returns the same job. Lease operations are in PostgresJobQueue.Leases.cs and
/// cross-owner scheduling reads in PostgresJobQueue.Schedules.cs.
/// </summary>
internal sealed partial class PostgresJobQueue(
    // The system worker and schedulers need cross-owner candidates. All owner operations use ownerContexts.
    IDbContextFactory<TayOsDbContext> contexts,
    OwnerDatabase ownerContexts,
    IOptions<JobRunnerOptions> options,
    JobSignals signals,
    ProtectedCache cache,
    IOwnerChangePublisher changes,
    TimeProvider? time = null) : IJobQueue, IInboxSyncScheduleStore, INewsRefreshScheduleStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly JobRunnerOptions _options = options.Value;

    public JobResult? ReadResult(JobSnapshot job) => cache.ReadJobResult(job);

    public bool TryReadResult(JobSnapshot job, out JobResult? result) => cache.TryReadJobResult(job, out result);

    public async Task<IReadOnlyList<JobSnapshot>> ListAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
        var jobs = db.Jobs.AsNoTracking();
        var active = await jobs.Where(j => j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running)
            .OrderBy(j => j.Sequence).ToListAsync(ct);
        var recent = await jobs.Where(j => j.Status != WorkItemStatus.Queued && j.Status != WorkItemStatus.Running)
            .OrderByDescending(j => j.UpdatedAt).Take(50).ToListAsync(ct);
        return active.Where(j => recent.All(terminal => terminal.Id != j.Id)).Concat(recent)
            .Select(j => j.ToSnapshot()).ToList();
    }

    public async Task<JobSnapshot?> GetAsync(Guid ownerId, Guid id, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
        return (await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct))?.ToSnapshot();
    }

    public async Task<JobSnapshot> EnqueueAsync(Guid ownerId, TabWorkRequest request, bool replaySafe, CancellationToken ct) =>
        (await (request.Kind is JobKind.RefreshNews or JobKind.DigestNews
            ? PersistenceAccessException.TranslateAsync(() => EnqueueCoreAsync(ownerId, request, replaySafe, ct))
            : EnqueueCoreAsync(ownerId, request, replaySafe, ct))).ToSnapshot();

    private async Task<Job> EnqueueCoreAsync(Guid ownerId, TabWorkRequest request, bool replaySafe, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Assign queue sequence numbers in commit order for each owner.
        await db.LockUserAsync(ct);

        var alias = request.ConnectionAlias;
        var key = JobAdmission.RequestKey(request.Id);
        CalendarChangePlan? calendarPlan = null;
        if (request.Kind == JobKind.PreviewCalendarChanges)
        {
            var change = request.CalendarChange ?? throw new CalendarChangeRejectedException("Select calendars and a UTC date range.");
            JobAdmission.ValidateCalendarChange(change);
            if (alias != change.Destination.Connection || await CalendarChangeSafety.ReadAsync(db, alias, ct) is null
                || change.Source is { } source && await CalendarChangeSafety.ReadAsync(db, source.Connection, ct) is null)
            {
                throw new CalendarChangeRejectedException("Select Outlook calendars from your own connections.");
            }
        }
        else if (request.Kind == JobKind.ApplyCalendarChanges)
        {
            var preview = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == request.PreviewJobId
                && j.Kind == JobKind.PreviewCalendarChanges && j.Status == WorkItemStatus.Completed, ct);
            if (preview is null || !cache.TryReadJobResult(preview.ToSnapshot(), out var review)
                || review?.CalendarPlan is not { } plan || plan.Owner != ownerId || plan.PreviewId != preview.Id
                || plan.Changes.Actions.Length == 0 || plan.Destination.Alias != preview.ConnectionAlias
                || plan.Request.Destination.Connection != plan.Destination.Alias || plan.Request.Source?.Connection != plan.Source?.Alias
                || request.CalendarChange is not null || alias is not null && alias != plan.Destination.Alias
                || plan.Expires <= await DatabaseTimeAsync(db, ct) || !await CalendarChangeSafety.IsCurrentAsync(db, plan, ct))
            {
                throw new CalendarChangeRejectedException("Confirm a current Outlook calendar preview. Create a fresh preview if it expired or the connection changed.");
            }
            calendarPlan = plan;
            alias = plan.Destination.Alias;
            key = JobAdmission.CalendarConfirmKey(preview.Id);
            replaySafe = false;
        }
        if (request.Kind == JobKind.ApplyCleanupPlan)
        {
            var preview = await db.Jobs.SingleOrDefaultAsync(j => j.Id == request.PreviewJobId
                && (j.Kind == JobKind.BuildCleanupPreview || j.Kind == JobKind.AgenticCleanupTurn
                    || j.Kind == JobKind.PrepareBriefingCleanup) && j.Status == WorkItemStatus.Completed, ct)
                ?? throw new InvalidOperationException("Confirm a completed cleanup preview before queueing cleanup.");
            alias = preview.ConnectionAlias;
            if (preview.Kind == JobKind.PrepareBriefingCleanup && (alias != request.ConnectionAlias
                || !await InboxBriefingStore.IsCurrentPreviewAsync(db, cache, preview, ct)))
            {
                throw new InvalidOperationException("The Inbox briefing changed. Prepare a new review.");
            }
            key = JobAdmission.CleanupConfirmKey(preview.Id);
        }

        if ((request.Kind == JobKind.PrepareBriefingCleanup) != (request.BriefingCleanup is not null)
            || request.BriefingCleanup is { } briefingRequest && (alias is null || !Enum.IsDefined(briefingRequest.Scope)
                || await InboxBriefingStore.ReadCurrentAsync(db, cache, alias, briefingRequest, ct) is null))
        {
            throw new InvalidOperationException("Select cleanup from the current Inbox briefing.");
        }

        JobAdmission.RequireConnectionRules(request, alias);

        if (alias is not null && !await db.MailboxAccounts.AnyAsync(a => a.Alias == alias, ct))
        {
            if (request.Kind == JobKind.TriageInbox) throw new InboxTriageNotDueException();
            throw new InvalidOperationException("The selected connection does not belong to this owner.");
        }

        if (request.Kind == JobKind.SyncCalendar)
        {
            var calendar = await db.ConnectedAccounts.Where(a => a.ConnectionId == alias
                    && (a.Capabilities & ConnectedAccountCapabilities.Calendar) != 0)
                .Select(a => new { a.Revision, a.CalendarSyncedAt }).SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("Select an owned account with calendar access to refresh its calendars.");
            // Rechecked under the owner lock: the account may have refreshed or reconnected since the scheduler listed it.
            if (request.FirstCalendarSyncRevision is { } revision && (calendar.Revision != revision || calendar.CalendarSyncedAt is not null))
            {
                throw new InvalidOperationException("This connection no longer needs its first calendar refresh.");
            }
        }
        else if (request.FirstCalendarSyncRevision is not null)
        {
            throw new InvalidOperationException("Only a calendar refresh can be a first calendar refresh.");
        }

        if (request.MessageId is { } messageId && (request.Kind != JobKind.SummarizeMessages
            || messageId.Length is 0 or > JobAdmission.MaxMessageIdLength
            || !await db.InboxMessages.AnyAsync(m => m.MailboxAlias == alias && m.ProviderMessageId == messageId, ct)))
        {
            throw new InvalidOperationException("Select a message from this owner's synced Inbox to summarize.");
        }

        if (request.Thread && request.MessageId is null)
        {
            throw new InvalidOperationException("Select a message to summarize its thread.");
        }

        var existing = await db.Jobs.SingleOrDefaultAsync(j => j.IdempotencyKey == key, ct);
        if (existing is not null)
        {
            if (calendarPlan is not null)
            {
                throw new CalendarChangeRejectedException("That calendar preview was already used. Create a fresh preview.");
            }
            if (existing.Kind != request.Kind || existing.ConnectionAlias != alias)
            {
                throw new InvalidOperationException("The request ID already belongs to a different job.");
            }
            if (request.Kind == JobKind.PreviewCalendarChanges
                && JsonSerializer.Deserialize<DashboardJobPayload>(existing.Payload)?.CalendarChange != request.CalendarChange)
            {
                throw new CalendarChangeRejectedException("The request ID already belongs to a different calendar selection.");
            }

            await RequireConfirmedDigestAsync(db, request, existing, ct);
            return existing;
        }

        if (await FindAliasedJobAsync(db, key, ct) is { } aliased)
        {
            if (aliased.Kind != request.Kind || aliased.ConnectionAlias != alias)
            {
                throw new InvalidOperationException("The request ID already belongs to a different job.");
            }

            await RequireConfirmedDigestAsync(db, request, aliased, ct);
            return aliased;
        }

        if (await ActiveJobAsync(db, request.Kind, alias, request.ScheduledNewsDueBeforeUtc, ct) is { } active)
        {
            return await AcknowledgeAsAsync(db, transaction, ownerId, key, active, ct);
        }

        Guid? triageConsent = request.Kind != JobKind.TriageInbox ? null
            : await InboxTriageStore.Due(db).Where(s => s.MailboxAlias == alias).Select(s => s.ConsentId).SingleOrDefaultAsync(ct)
                ?? throw new InboxTriageNotDueException();

        string payload;
        if (request.Kind == JobKind.RefreshNews)
        {
            var ids = await db.NewsSubscriptions.Where(feed => !feed.IsPaused && !feed.FeedSignInRequired)
                .OrderBy(feed => feed.Id).Select(feed => feed.Id).ToArrayAsync(ct);
            var lists = await db.NewsOpmlLists.OrderBy(list => list.Id).Select(list => list.Id).ToArrayAsync(ct);
            payload = JsonSerializer.Serialize(new NewsRefreshPayload(ids, lists));
        }
        else
        {
            payload = JsonSerializer.Serialize(new DashboardJobPayload(request.Source, request.Title, request.Description,
                request.MessageId, request.Thread)
            {
                CalendarChange = request.Kind == JobKind.PreviewCalendarChanges ? request.CalendarChange : null,
                CalendarPreviewId = calendarPlan?.PreviewId,
                CleanupChat = request.CleanupChat,
                BriefingCleanup = request.BriefingCleanup,
                InboxTriageConsentId = triageConsent
            });
        }

        var job = NewJob(ownerId, request.Kind, alias, key, replaySafe, payload, await DatabaseTimeAsync(db, ct));
        if (request.Kind == JobKind.ApplyCleanupPlan)
        {
            // The owner confirms the exact, unexpired preview they reviewed; it binds this one apply job.
            await CleanupPlanStore.ConfirmAsync(db, request.PreviewJobId!.Value, request.ConfirmationDigest, job.Id, _time.GetUtcNow(), ct);
        }
        if (calendarPlan is not null)
        {
            job.Result = cache.SealJobResult(ownerId, job.ExecutionId, JsonSerializer.Serialize(calendarPlan.InitialApplyResult()));
        }
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        signals.Worker.Pulse();
        changes.Publish(ownerId, ChangeTopic.Jobs);
        return job;
    }

    // The job a request is acknowledged as instead of queueing another, by the kind's JobAdmission.Coalescing scope.
    private static Task<Job?> ActiveJobAsync(TayOsDbContext db, JobKind kind, string? alias, DateTimeOffset? newsDueBeforeUtc,
        CancellationToken ct)
    {
        var active = db.Jobs.Where(j => j.Kind == kind && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running));
        return JobAdmission.Coalescing(kind) switch
        {
            JobCoalescing.SameKind => active.OrderByDescending(j => j.Sequence).FirstOrDefaultAsync(ct),
            JobCoalescing.SameKindAndConnection => active.Where(j => j.ConnectionAlias == alias).OrderBy(j => j.Sequence).FirstOrDefaultAsync(ct),
            JobCoalescing.NewsRefresh => ExistingNewsRefresh(db, newsDueBeforeUtc, ct),
            _ => Task.FromResult<Job?>(null)
        };
    }

    // A repeated confirmation returns the original apply job only for the exact preview it confirmed.
    private static async Task RequireConfirmedDigestAsync(TayOsDbContext db, TabWorkRequest request, Job job, CancellationToken ct)
    {
        if (request.Kind == JobKind.ApplyCleanupPlan && !await db.CleanupPlans.AnyAsync(p => p.Id == request.PreviewJobId
                && p.ApplyJobId == job.Id && p.Digest == request.ConfirmationDigest, ct))
        {
            throw new InvalidOperationException("The preview changed after you reviewed it. Review it again before applying.");
        }
    }

    public async Task<JobSnapshot?> RetryAsync(Guid ownerId, Guid id, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);

        var original = await db.Jobs.SingleOrDefaultAsync(j => j.Id == id && j.ReplaySafe
            && (j.Status == WorkItemStatus.Failed || j.Status == WorkItemStatus.Reconnect), ct);
        if (original is null)
        {
            return null;
        }

        var key = JobAdmission.RetryKey(id);
        var existing = await db.Jobs.SingleOrDefaultAsync(j => j.IdempotencyKey == key, ct)
            ?? await FindAliasedJobAsync(db, key, ct);
        if (existing is not null)
        {
            return existing.ToSnapshot();
        }

        // As in EnqueueAsync, retrying a News refresh or a digest while one is active is acknowledged as that job.
        if (JobAdmission.Coalescing(original.Kind) is JobCoalescing.NewsRefresh or JobCoalescing.SameKind
            && await ActiveJobAsync(db, original.Kind, original.ConnectionAlias, null, ct) is { } active)
        {
            return (await AcknowledgeAsAsync(db, transaction, ownerId, key, active, ct)).ToSnapshot();
        }

        var job = NewJob(ownerId, original.Kind, original.ConnectionAlias, key, original.ReplaySafe,
            original.Payload, await DatabaseTimeAsync(db, ct));
        job.ExecutionId = original.ExecutionId;
        job.Checkpoint = original.Checkpoint;
        job.Progress = original.Progress;
        job.Result = original.Result;
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        signals.Worker.Pulse();
        changes.Publish(ownerId, ChangeTopic.Jobs);
        return job.ToSnapshot();
    }

    private static Job NewJob(Guid ownerId, JobKind kind, string? alias, string key, bool replaySafe, string payload, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        return new Job
        {
            Id = id, ExecutionId = id, OwnerId = ownerId, Kind = kind, ConnectionAlias = alias,
            Lane = JobAdmission.Lane(kind, alias),
            IdempotencyKey = key, ReplaySafe = replaySafe, Payload = payload,
            CreatedAt = now, UpdatedAt = now, AvailableAt = now
        };
    }

    internal static IQueryable<Job> CoalescingNewsJobs(IQueryable<Job> jobs, DateTimeOffset? dueBeforeUtc) =>
        jobs.Where(job => job.Kind == JobKind.RefreshNews
            && (job.Status == WorkItemStatus.Queued || job.Status == WorkItemStatus.Running
                || (dueBeforeUtc != null && job.UpdatedAt > dueBeforeUtc)));

    private static Task<Job?> ExistingNewsRefresh(TayOsDbContext db, DateTimeOffset? dueBeforeUtc, CancellationToken ct) =>
        CoalescingNewsJobs(db.Jobs, dueBeforeUtc)
            .OrderByDescending(job => job.Status == WorkItemStatus.Queued || job.Status == WorkItemStatus.Running)
            .ThenByDescending(job => job.Sequence).FirstOrDefaultAsync(ct);

    private static Task<Job?> FindAliasedJobAsync(TayOsDbContext db, string key, CancellationToken ct) =>
        db.Jobs.SingleOrDefaultAsync(job => db.JobRequestAliases.Any(a => a.IdempotencyKey == key && a.JobId == job.Id), ct);

    // Records that this request was acknowledged with an existing job, so replaying it returns the same job.
    private static async Task<Job> AcknowledgeAsAsync(TayOsDbContext db,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, Guid ownerId, string key, Job job, CancellationToken ct)
    {
        db.JobRequestAliases.Add(new JobRequestAlias { OwnerId = ownerId, IdempotencyKey = key, JobId = job.Id });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return job;
    }
}
