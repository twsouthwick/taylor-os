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

internal sealed class PostgresJobQueue(
    IDbContextFactory<TayOsDbContext> contexts,
    OwnerScopedDbContextFactory ownerContexts,
    IOptions<JobRunnerOptions> options,
    JobSignals signals,
    ProtectedCache cache,
    IOwnerChangePublisher changes,
    TimeProvider? time = null) : IJobQueue, IInboxSyncScheduleStore, INewsRefreshScheduleStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    // Matches the inbox_messages.ProviderMessageId column.
    private const int MaxMessageIdLength = 512;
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
        var keys = candidates.Select(a => "request:" + FirstCalendarSyncRequestId(a.ConnectionId, a.Revision)).ToList();
        var attempted = (await db.Jobs.IgnoreQueryFilters().Where(j => keys.Contains(j.IdempotencyKey)).Select(j => j.IdempotencyKey)
            .Concat(db.JobRequestAliases.IgnoreQueryFilters().Where(a => keys.Contains(a.IdempotencyKey)).Select(a => a.IdempotencyKey))
            .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        return candidates.Where(a => !attempted.Contains("request:" + FirstCalendarSyncRequestId(a.ConnectionId, a.Revision)))
            .Select(a => (a.OwnerId, a.ConnectionId, a.Revision)).ToList();
    }

    internal static string FirstCalendarSyncRequestId(string alias, Guid revision) => $"calendar-first-sync:{alias}:{revision:N}";

    public async Task<List<Guid>> ListDueOwnersAsync(DateTimeOffset dueBefore, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // Only owner IDs cross scopes; the queue rechecks eligibility under the owner's lock.
        var coalescing = CoalescingNewsJobs(db.Jobs.IgnoreQueryFilters(), dueBefore);
        return await db.NewsSubscriptions.IgnoreQueryFilters().Where(feed => !feed.IsPaused && !feed.FeedSignInRequired)
            .Select(feed => feed.OwnerId).Union(db.NewsOpmlLists.IgnoreQueryFilters().Select(list => list.OwnerId)).Distinct()
            .Where(owner => !coalescing.Any(job => job.OwnerId == owner)).ToListAsync(ct);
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
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);

        var alias = request.ConnectionAlias;
        var key = $"request:{request.Id}";
        CalendarChangePlan? calendarPlan = null;
        if (request.Kind == JobKind.PreviewCalendarChanges)
        {
            var change = request.CalendarChange ?? throw new CalendarChangeRejectedException("Select calendars and a UTC date range.");
            ValidateCalendarChange(change);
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
            key = $"calendar-confirm:{preview.Id:N}";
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
            key = $"confirm:{preview.Id:N}";
        }

        if ((request.Kind == JobKind.PrepareBriefingCleanup) != (request.BriefingCleanup is not null)
            || request.BriefingCleanup is { } briefingRequest && (alias is null || !Enum.IsDefined(briefingRequest.Scope)
                || await InboxBriefingStore.ReadCurrentAsync(db, cache, alias, briefingRequest, ct) is null))
        {
            throw new InvalidOperationException("Select cleanup from the current Inbox briefing.");
        }

        if ((request.Kind == JobKind.AgenticCleanupTurn) != (request.CleanupChat is not null)
            || request.CleanupChat is { IsValid: false })
        {
            throw new InvalidOperationException(
                $"Ask for cleanup in at most {CleanupChatTurn.MaxMessageLength} characters, with at most {CleanupChatTurn.MaxHistory} earlier requests.");
        }

        if (request.Kind == JobKind.RefreshNews && alias is not null)
        {
            throw new InvalidOperationException("News refresh does not use a mailbox connection.");
        }

        if (request.Kind == JobKind.DigestMessages && alias is not null)
        {
            throw new InvalidOperationException("The Messages digest covers every connection; don't select one.");
        }

        if (request.Kind == JobKind.DigestNews && alias is not null)
        {
            throw new InvalidOperationException("The News digest does not use a mailbox connection.");
        }

        if (alias is null && request.Kind is not (JobKind.AnalyzeDashboard or JobKind.RefreshNews or JobKind.DigestMessages or JobKind.DigestNews))
        {
            throw new InvalidOperationException("Select a connection before queueing this job.");
        }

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
            || messageId.Length is 0 or > MaxMessageIdLength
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

        // One digest refresh at a time: a request while one is queued or running is acknowledged as that job.
        if (request.Kind is JobKind.DigestMessages or JobKind.DigestNews
            && await ActiveDigestAsync(db, request.Kind, ct) is { } activeDigest)
        {
            return await AcknowledgeAsAsync(db, transaction, ownerId, key, activeDigest, ct);
        }

        // Likewise one calendar refresh per connection, so a manual refresh and the scheduler's first one don't both run.
        if (request.Kind == JobKind.SyncCalendar && await db.Jobs.Where(j => j.ConnectionAlias == alias && j.Kind == JobKind.SyncCalendar
                && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running))
            .OrderBy(j => j.Sequence).FirstOrDefaultAsync(ct) is { } activeCalendar)
        {
            return await AcknowledgeAsAsync(db, transaction, ownerId, key, activeCalendar, ct);
        }

        if (request.Kind is JobKind.SyncInbox or JobKind.TriageInbox
            && await db.Jobs.Where(j => j.ConnectionAlias == alias && j.Kind == request.Kind
                && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running))
            .OrderBy(j => j.Sequence).FirstOrDefaultAsync(ct) is { } activeInboxJob)
        {
            return await AcknowledgeAsAsync(db, transaction, ownerId, key, activeInboxJob, ct);
        }

        Guid? triageConsent = request.Kind != JobKind.TriageInbox ? null
            : await InboxTriageStore.Due(db).Where(s => s.MailboxAlias == alias).Select(s => s.ConsentId).SingleOrDefaultAsync(ct)
                ?? throw new InboxTriageNotDueException();

        string payload;
        if (request.Kind == JobKind.RefreshNews)
        {
            var refresh = await ExistingNewsRefresh(db, request.ScheduledNewsDueBeforeUtc, ct);
            if (refresh is not null)
            {
                return await AcknowledgeAsAsync(db, transaction, ownerId, key, refresh, ct);
            }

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

    private static Task<Job?> ActiveDigestAsync(TayOsDbContext db, JobKind kind, CancellationToken ct) =>
        db.Jobs.Where(j => j.Kind == kind
                && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running))
            .OrderByDescending(j => j.Sequence).FirstOrDefaultAsync(ct)!;

    // A repeated confirmation returns the original apply job only for the exact preview it confirmed.
    private static async Task RequireConfirmedDigestAsync(TayOsDbContext db, TabWorkRequest request, Job job, CancellationToken ct)
    {
        if (request.Kind == JobKind.ApplyCleanupPlan && !await db.CleanupPlans.AnyAsync(p => p.Id == request.PreviewJobId
                && p.ApplyJobId == job.Id && p.Digest == request.ConfirmationDigest, ct))
        {
            throw new InvalidOperationException("The preview changed after you reviewed it. Review it again before applying.");
        }
    }

    private static void ValidateCalendarChange(CalendarChangeRequest change)
    {
        _ = change.GetWindow();
        if (!Valid(change.Destination) || change.Source is { } source && !Valid(source)
            || change.Source == change.Destination || change.Source is null && change.RemoveMissing)
        {
            throw new CalendarChangeRejectedException("Select a destination and, for import, a different source calendar.");
        }

        static bool Valid(CalendarSelection? selection) =>
            selection is not null && !string.IsNullOrWhiteSpace(selection.Connection) && selection.Connection.Length <= 120
            && !string.IsNullOrWhiteSpace(selection.CalendarId) && selection.CalendarId.Length <= 1024;
    }

    public async Task<JobSnapshot?> RetryAsync(Guid ownerId, Guid id, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);

        var original = await db.Jobs.SingleOrDefaultAsync(j => j.Id == id && j.ReplaySafe
            && (j.Status == WorkItemStatus.Failed || j.Status == WorkItemStatus.Reconnect), ct);
        if (original is null)
        {
            return null;
        }

        var key = $"retry:{id:N}";
        var existing = await db.Jobs.SingleOrDefaultAsync(j => j.IdempotencyKey == key, ct)
            ?? await FindAliasedJobAsync(db, key, ct);
        if (existing is not null)
        {
            return existing.ToSnapshot();
        }

        if (original.Kind == JobKind.RefreshNews && await ExistingNewsRefresh(db, null, ct) is { } refresh)
        {
            return (await AcknowledgeAsAsync(db, transaction, ownerId, key, refresh, ct)).ToSnapshot();
        }

        // As in EnqueueAsync, retrying a digest while one is queued or running is acknowledged as that job.
        if (original.Kind is JobKind.DigestMessages or JobKind.DigestNews
            && await ActiveDigestAsync(db, original.Kind, ct) is { } activeDigest)
        {
            return (await AcknowledgeAsAsync(db, transaction, ownerId, key, activeDigest, ct)).ToSnapshot();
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

    public async Task<bool> CancelAsync(Guid ownerId, Guid id, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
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
        return job.ToSnapshot();
    }

    public async Task<bool> RenewAsync(JobSnapshot job, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(job.OwnerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockCapacityAsync(db, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs SET "LeaseUntil" = clock_timestamp() + {_options.LeaseDuration}
            WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
              AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp()
              AND (NOT "CancelRequested" OR {job.Kind == JobKind.ApplyCalendarChanges})
            """, ct);
        await transaction.CommitAsync(ct);
        return updated != 0;
    }

    public Task<bool> CheckpointAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct) =>
        CheckpointCoreAsync(job, checkpoint, progress, message, result, allowAfterCancellation: false, ct);

    public Task<bool> CheckpointCalendarReceiptAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct) =>
        CheckpointCoreAsync(job, checkpoint, progress, message, result,
            allowAfterCancellation: job.Kind == JobKind.ApplyCalendarChanges, ct);

    private async Task<bool> CheckpointCoreAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result,
        bool allowAfterCancellation, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(job.OwnerId, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs SET "Checkpoint" = {checkpoint}, "Progress" = {progress}, "Message" = {message},
                            "Result" = CAST({cache.SealJobResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result))} AS jsonb),
                            "UpdatedAt" = clock_timestamp()
            WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
              AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp()
              AND (NOT "CancelRequested" OR {allowAfterCancellation})
            """, ct);
        if (updated != 0)
        {
            changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        }

        return updated != 0;
    }

    public async Task<bool> FinishAsync(JobSnapshot job, WorkItemStatus status, string message, string? error,
        JobResult? result, TimeSpan delay, CancellationToken ct, bool requireCancellation = false)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(job.OwnerId, ct);
        // The attempt's running Copilot sessions end in the same statement, from the job's final status.
        var updated = (await db.Database.SqlQuery<int>($"""
            WITH finished AS (
                UPDATE jobs
                SET "Status" = CASE WHEN "CancelRequested" THEN 'Cancelled' ELSE {status.ToString()} END,
                    "Message" = CASE WHEN "CancelRequested" THEN 'Cancelled.' ELSE {message} END,
                    "Error" = CASE WHEN "CancelRequested" THEN NULL ELSE {error} END,
                    "Result" = CASE WHEN "CancelRequested" THEN "Result"
                               ELSE COALESCE(CAST({(result is null ? null : cache.SealJobResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(result)))} AS jsonb), "Result") END,
                    "Progress" = CASE WHEN NOT "CancelRequested" AND {status == WorkItemStatus.Completed} THEN 100 ELSE "Progress" END,
                    "UpdatedAt" = clock_timestamp(), "AvailableAt" = clock_timestamp() + {delay},
                    "CompletedAt" = CASE WHEN NOT "CancelRequested" AND {status == WorkItemStatus.Queued} THEN NULL ELSE clock_timestamp() END,
                    "LeaseToken" = NULL, "LeaseUntil" = NULL
                WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
                  AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp()
                  AND (NOT {requireCancellation} OR "CancelRequested")
                RETURNING "OwnerId", "Id", "Attempts", "Status"),
            ended AS (
                UPDATE copilot_sessions AS s
                SET "Status" = CASE f."Status" WHEN 'Completed' THEN 'Completed' WHEN 'Cancelled' THEN 'Cancelled' ELSE 'Failed' END,
                    "EndedAtUtc" = clock_timestamp()
                FROM finished AS f
                WHERE s."OwnerId" = f."OwnerId" AND s."JobId" = f."Id" AND s."Attempt" = f."Attempts" AND s."Status" = 'Running'
                RETURNING 1)
            SELECT count(*)::int AS "Value" FROM finished
            """).ToListAsync(ct)).Single();
        if (updated != 0)
        {
            signals.Worker.Pulse();
            if (status == WorkItemStatus.Completed && job.Kind is JobKind.SyncInbox or JobKind.TriageInbox)
                signals.InboxSchedule.Pulse();
            changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        }

        return updated != 0;
    }

    private static Job NewJob(Guid ownerId, JobKind kind, string? alias, string key, bool replaySafe, string payload, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        return new Job
        {
            Id = id, ExecutionId = id, OwnerId = ownerId, Kind = kind, ConnectionAlias = alias,
            Lane = kind switch
            {
                JobKind.RefreshNews or JobKind.DigestNews => ":news",
                JobKind.DigestMessages => ":messages",
                _ => alias ?? ""
            },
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

    private static Task LockCapacityAsync(TayOsDbContext db, CancellationToken ct) =>
        // Serialize capacity checks with renewals so an uncommitted renewal cannot hide an occupied slot.
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('taylor-os:web-job-capacity', 0))", ct);

    private static async Task<DateTimeOffset> DatabaseTimeAsync(TayOsDbContext db, CancellationToken ct) =>
        (await db.Database.SqlQuery<DateTimeOffset>($"""SELECT clock_timestamp() AS "Value" """).ToListAsync(ct)).Single();
}
