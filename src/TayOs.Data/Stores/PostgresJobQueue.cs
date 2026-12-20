using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
    Task<JobSnapshot> EnqueueAsync(TabWorkRequest request, bool replaySafe, CancellationToken ct);
    Task<IReadOnlyList<JobSnapshot>> ListAsync(CancellationToken ct);
    Task<JobSnapshot?> GetAsync(Guid id, CancellationToken ct);
    Task<JobSnapshot?> RetryAsync(Guid id, CancellationToken ct);
    Task<bool> CancelAsync(Guid id, CancellationToken ct);
    JobResult? ReadResult(JobSnapshot job);
    bool TryReadResult(JobSnapshot job, out JobResult? result);
}

/// <summary>
/// The durable, owner-scoped job queue. This file admits work: under the owner lock, enqueue and retry check the request
/// (<see cref="JobAdmission"/> for rules that need no data), coalesce it with active work, and record an idempotency key
/// or request alias so a replayed request returns the same job. <see cref="PostgresJobSystemStore"/> owns claims,
/// lease operations and cross-owner scheduling reads.
/// </summary>
internal sealed partial class PostgresJobQueue(
    IUserDbContextFactory contexts,
    ICurrentUser currentUser,
    JobSignals signals,
    ProtectedCache cache,
    IOwnerChangePublisher changes,
    TimeProvider? time = null,
    IEnumerable<JobRegistration>? registrations = null) : IJobQueue
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    // Kinds without a registration are admitted with the defaults: the connection's lane and no coalescing.
    private readonly IReadOnlyDictionary<JobKind, JobRegistration> _registrations =
        (registrations ?? []).GroupBy(registration => registration.Kind).ToDictionary(group => group.Key, group => group.First());

    private JobRegistration? Registration(JobKind kind) => _registrations.GetValueOrDefault(kind);

    private JobCoalescing Coalescing(JobKind kind) => Registration(kind)?.Coalescing ?? JobCoalescing.None;
    public JobResult? ReadResult(JobSnapshot job) => cache.ReadJobResult(RequireOwnedResult(job));

    public bool TryReadResult(JobSnapshot job, out JobResult? result) => cache.TryReadJobResult(RequireOwnedResult(job), out result);

    private JobSnapshot RequireOwnedResult(JobSnapshot job) => job.OwnerId == currentUser.User.Id
        ? job : throw new UnauthorizedAccessException("The job does not belong to the current user.");

    public async Task<IReadOnlyList<JobSnapshot>> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var jobs = db.Jobs.AsNoTracking();
        var active = await jobs.Where(j => j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running)
            .OrderBy(j => j.Sequence).ToListAsync(ct);
        var recent = await jobs.Where(j => j.Status != WorkItemStatus.Queued && j.Status != WorkItemStatus.Running)
            .OrderByDescending(j => j.UpdatedAt).Take(50).ToListAsync(ct);
        return active.Where(j => recent.All(terminal => terminal.Id != j.Id)).Concat(recent)
            .Select(j => j.ToSnapshot()).ToList();
    }

    public async Task<JobSnapshot?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        return (await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct))?.ToSnapshot();
    }

    public async Task<JobSnapshot> EnqueueAsync(TabWorkRequest request, bool replaySafe, CancellationToken ct) =>
        (await (request.Kind == NewsJobKinds.RefreshNews || request.Kind == NewsJobKinds.DigestNews
            ? PersistenceAccessException.TranslateAsync(() => EnqueueCoreAsync(request, replaySafe, ct))
            : EnqueueCoreAsync(request, replaySafe, ct))).ToSnapshot();

    private async Task<Job> EnqueueCoreAsync(TabWorkRequest request, bool replaySafe, CancellationToken ct)
    {
        // Assign queue sequence numbers in commit order for each owner.
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var ownerId = db.RequiredOwnerId;

        var alias = request.ConnectionAlias;
        var key = Registration(request.Kind)?.IdempotencyKey?.Invoke(request) ?? JobAdmission.RequestKey(request.Id);
        CalendarChangePlan? calendarPlan = null;
        if (request.Kind == CalendarJobKinds.PreviewCalendarChanges)
        {
            var change = request.CalendarChange ?? throw new CalendarChangeRejectedException("Select calendars and a UTC date range.");
            JobAdmission.ValidateCalendarChange(change);
            if (alias != change.Destination.Connection || await CalendarChangeSafety.ReadAsync(db, alias, ct) is null
                || change.Source is { } source && await CalendarChangeSafety.ReadAsync(db, source.Connection, ct) is null)
            {
                throw new CalendarChangeRejectedException("Select Outlook calendars from your own connections.");
            }
        }
        else if (request.Kind == CalendarJobKinds.ApplyCalendarChanges)
        {
            var preview = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == request.PreviewJobId
                && j.Kind == CalendarJobKinds.PreviewCalendarChanges && j.Status == WorkItemStatus.Completed, ct);
            if (preview is null || !cache.TryReadJobResult(preview.ToSnapshot(), out var review)
                || review?.CalendarPlan is not { } plan || plan.Owner != ownerId || plan.PreviewId != preview.Id
                || plan.Changes.Actions.Length == 0 || plan.Destination.Alias != preview.ConnectionAlias
                || plan.Request.Destination.Connection != plan.Destination.Alias || plan.Request.Source?.Connection != plan.Source?.Alias
                || request.CalendarChange is not null || alias is not null && alias != plan.Destination.Alias
                || plan.Expires <= await PostgresJobSystemStore.DatabaseTimeAsync(db, ct) || !await CalendarChangeSafety.IsCurrentAsync(db, plan, ct))
            {
                throw new CalendarChangeRejectedException("Confirm a current Outlook calendar preview. Create a fresh preview if it expired or the connection changed.");
            }
            calendarPlan = plan;
            alias = plan.Destination.Alias;
            replaySafe = false;
        }
        if (request.Kind == MailJobKinds.ApplyCleanupPlan)
        {
            var preview = await db.Jobs.SingleOrDefaultAsync(j => j.Id == request.PreviewJobId
                && (j.Kind == MailJobKinds.BuildCleanupPreview || j.Kind == MailJobKinds.AgenticCleanupTurn
                    || j.Kind == MailJobKinds.PrepareBriefingCleanup) && j.Status == WorkItemStatus.Completed, ct)
                ?? throw new InvalidOperationException("Confirm a completed cleanup preview before queueing cleanup.");
            alias = preview.ConnectionAlias;
            if (preview.Kind == MailJobKinds.PrepareBriefingCleanup && (alias != request.ConnectionAlias
                || !await InboxBriefingStore.IsCurrentPreviewAsync(db, cache, preview, ct)))
            {
                throw new InvalidOperationException("The Inbox briefing changed. Prepare a new review.");
            }
        }

        if ((request.Kind == MailJobKinds.PrepareBriefingCleanup) != (request.BriefingCleanup is not null)
            || request.BriefingCleanup is { } briefingRequest && (alias is null || !Enum.IsDefined(briefingRequest.Scope)
                || await InboxBriefingStore.ReadCurrentAsync(db, cache, alias, briefingRequest, ct) is null))
        {
            throw new InvalidOperationException("Select cleanup from the current Inbox briefing.");
        }

        JobAdmission.RequireConnectionRules(request, alias, Registration(request.Kind)?.Connection);

        if (alias is not null && !await db.AccountConnections.AnyAsync(a => a.Alias == alias, ct))
        {
            if (request.Kind == MailJobKinds.TriageInbox) throw new InboxTriageNotDueException();
            throw new InvalidOperationException("The selected connection does not belong to this owner.");
        }

        if (request.Kind == CalendarJobKinds.SyncCalendar && !await db.ConnectedAccounts.AnyAsync(a => a.ConnectionId == alias
                && (a.Capabilities & ConnectedAccountCapabilities.Calendar) != 0, ct))
        {
            throw new InvalidOperationException("Select an owned account with calendar access to refresh its calendars.");
        }

        if (request.MessageId is { } messageId && (request.Kind != MailJobKinds.SummarizeMessages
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
            if (request.Kind == CalendarJobKinds.PreviewCalendarChanges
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

        if (await ActiveJobAsync(db, request.Kind, Coalescing(request.Kind), alias, request.ScheduledNewsDueBeforeUtc, ct) is { } active)
        {
            return await AcknowledgeAsAsync(locked, key, active, ct);
        }

        Guid? triageConsent = request.Kind != MailJobKinds.TriageInbox ? null
            : await InboxTriageStore.Due(db).Where(s => s.MailboxAlias == alias).Select(s => s.ConsentId).SingleOrDefaultAsync(ct)
                ?? throw new InboxTriageNotDueException();

        string payload;
        if (Registration(request.Kind)?.CreatePayload(request) is { } modulePayload)
        {
            payload = modulePayload;
        }
        else if (request.Kind == NewsJobKinds.RefreshNews)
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
                CalendarChange = request.Kind == CalendarJobKinds.PreviewCalendarChanges ? request.CalendarChange : null,
                CalendarPreviewId = calendarPlan?.PreviewId,
                CleanupChat = request.CleanupChat,
                BriefingCleanup = request.BriefingCleanup,
                InboxTriageConsentId = triageConsent
            });
        }

        var job = NewJob(request.Kind, Lane(request.Kind, alias), alias, key, replaySafe, payload, await PostgresJobSystemStore.DatabaseTimeAsync(db, ct));
        if (request.Kind == MailJobKinds.ApplyCleanupPlan)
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
        await locked.CommitAsync(ct);
        signals.Worker.Pulse();
        changes.Publish(ownerId, ChangeTopic.Jobs);
        return job;
    }

    private string Lane(JobKind kind, string? alias) => Registration(kind)?.LaneFor(alias) ?? alias ?? "";

    // The job a request is acknowledged as instead of queueing another, by the kind's registered coalescing.
    private static Task<Job?> ActiveJobAsync(TayOsDbContext db, JobKind kind, JobCoalescing coalescing, string? alias,
        DateTimeOffset? dueBeforeUtc, CancellationToken ct)
    {
        var active = db.Jobs.Where(j => j.Kind == kind && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running));
        return coalescing switch
        {
            JobCoalescing.SameKind => active.OrderByDescending(j => j.Sequence).FirstOrDefaultAsync(ct),
            JobCoalescing.SameKindAndConnection => active.Where(j => j.ConnectionAlias == alias).OrderBy(j => j.Sequence).FirstOrDefaultAsync(ct),
            JobCoalescing.SameKindOrFinishedSinceDue => CoalescingJobs(db.Jobs, kind, dueBeforeUtc)
                .OrderByDescending(job => job.Status == WorkItemStatus.Queued || job.Status == WorkItemStatus.Running)
                .ThenByDescending(job => job.Sequence).FirstOrDefaultAsync(ct),
            _ => Task.FromResult<Job?>(null)
        };
    }

    // A repeated confirmation returns the original apply job only for the exact preview it confirmed.
    private static async Task RequireConfirmedDigestAsync(TayOsDbContext db, TabWorkRequest request, Job job, CancellationToken ct)
    {
        if (request.Kind == MailJobKinds.ApplyCleanupPlan && !await db.CleanupPlans.AnyAsync(p => p.Id == request.PreviewJobId
                && p.ApplyJobId == job.Id && p.Digest == request.ConfirmationDigest, ct))
        {
            throw new InvalidOperationException("The preview changed after you reviewed it. Review it again before applying.");
        }
    }

    public async Task<JobSnapshot?> RetryAsync(Guid id, CancellationToken ct)
    {
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
        var db = locked.Db;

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

        // As in EnqueueAsync, retrying an owner-wide refresh or digest while one is active is acknowledged as that job.
        var coalescing = Coalescing(original.Kind);
        if (coalescing is JobCoalescing.SameKindOrFinishedSinceDue or JobCoalescing.SameKind
            && await ActiveJobAsync(db, original.Kind, coalescing, original.ConnectionAlias, null, ct) is { } active)
        {
            return (await AcknowledgeAsAsync(locked, key, active, ct)).ToSnapshot();
        }

        var job = NewJob(original.Kind, Lane(original.Kind, original.ConnectionAlias), original.ConnectionAlias, key, original.ReplaySafe,
            original.Payload, await PostgresJobSystemStore.DatabaseTimeAsync(db, ct));
        job.ExecutionId = original.ExecutionId;
        job.Checkpoint = original.Checkpoint;
        job.Progress = original.Progress;
        job.Result = original.Result;
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        signals.Worker.Pulse();
        changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        return job.ToSnapshot();
    }

    private static Job NewJob(JobKind kind, string lane, string? alias, string key, bool replaySafe, string payload, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        return new Job
        {
            Id = id, ExecutionId = id, Kind = kind, ConnectionAlias = alias,
            Lane = lane,
            IdempotencyKey = key, ReplaySafe = replaySafe, Payload = payload,
            CreatedAt = now, UpdatedAt = now, AvailableAt = now
        };
    }

    /// <summary>Active jobs of <paramref name="kind"/>, and those that finished after a scheduled request was due.</summary>
    internal static IQueryable<Job> CoalescingJobs(IQueryable<Job> jobs, JobKind kind, DateTimeOffset? dueBeforeUtc) =>
        jobs.Where(job => job.Kind == kind
            && (job.Status == WorkItemStatus.Queued || job.Status == WorkItemStatus.Running
                || (dueBeforeUtc != null && job.UpdatedAt > dueBeforeUtc)));

    private static Task<Job?> FindAliasedJobAsync(TayOsDbContext db, string key, CancellationToken ct) =>
        db.Jobs.SingleOrDefaultAsync(job => db.JobRequestAliases.Any(a => a.IdempotencyKey == key && a.JobId == job.Id), ct);

    // Records that this request was acknowledged with an existing job, so replaying it returns the same job.
    private static async Task<Job> AcknowledgeAsAsync(OwnerLockedDbContext locked, string key, Job job, CancellationToken ct)
    {
        locked.Db.JobRequestAliases.Add(new JobRequestAlias { IdempotencyKey = key, JobId = job.Id });
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        return job;
    }

    public async Task<bool> CancelAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs
            SET "CancelRequested" = true, "UpdatedAt" = clock_timestamp(),
                "Status" = CASE WHEN "Status" = 'Queued' THEN 'Cancelled' ELSE "Status" END,
                "CompletedAt" = CASE WHEN "Status" = 'Queued' THEN clock_timestamp() ELSE NULL END,
                "Error" = CASE WHEN "Status" = 'Queued' THEN NULL ELSE "Error" END,
                "Message" = CASE WHEN "Status" = 'Queued' THEN 'Cancelled.' ELSE 'Cancellation requested.' END
            WHERE "OwnerId" = {ownerId} AND "Id" = {id} AND "Status" IN ('Queued', 'Running') AND NOT "CancelRequested"
            """, ct);
        if (updated != 0)
        {
            signals.Worker.Pulse();
            changes.Publish(ownerId, ChangeTopic.Jobs);
        }

        return updated != 0;
    }
}
