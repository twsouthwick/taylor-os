using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Services;
/// <summary>
/// Cross-owner scheduling reads. They only list candidates; each job is admitted owner-scoped under the owner lock,
/// which rechecks eligibility.
/// </summary>
internal sealed partial class PostgresJobQueue
{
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
        var coalescing = CoalescingNewsJobs(db.Jobs.IgnoreQueryFilters(), dueBefore);
        return await db.NewsSubscriptions.IgnoreQueryFilters().Where(feed => !feed.IsPaused && !feed.FeedSignInRequired)
            .Select(feed => feed.OwnerId).Union(db.NewsOpmlLists.IgnoreQueryFilters().Select(list => list.OwnerId)).Distinct()
            .Where(owner => !coalescing.Any(job => job.OwnerId == owner)).ToListAsync(ct);
    }
}
