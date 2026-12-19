using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record TriageTarget(string Id, int Version, string? Fingerprint);
internal sealed record TriageThread(string Key, string? ConversationId, TriageTarget[] Targets);
internal sealed record TriageAttempt(Guid Grant, Guid Consent, Guid Sweep);
internal sealed record SavedTriage(Guid Grant, int Version, string Fingerprint, BriefingSection Section,
    string Summary, string Why, string[] Actions);
internal sealed class InboxTriageNotDueException() : InvalidOperationException("This mailbox no longer needs automatic triage.");
internal sealed class InboxTriageSupersededException() : InvalidOperationException("Automatic triage was turned off or the account changed.");
internal sealed class InboxTriageChangedException() : InvalidOperationException("The Inbox changed during triage.");
internal sealed class InboxTriageReconnectException() : InvalidOperationException("Reconnect the mailbox in Accounts before triaging it.");

internal sealed class InboxTriageStore(OwnerScopedDbContextFactory owners, IDbContextFactory<TayOsDbContext> contexts,
    ProtectedCache cache, TimeProvider clock, JobSignals signals, IOwnerChangePublisher changes)
{
    public async Task<InboxTriageStatus?> StatusAsync(Guid owner, string alias, CancellationToken ct)
    {
        await using var db = await owners.CreateDbContextAsync(owner, ct);
        var grant = await MailGrantAsync(db, alias, ct);
        if (grant is null) return null;
        var state = await db.InboxTriageStates.AsNoTracking().SingleOrDefaultAsync(s => s.MailboxAlias == alias && s.GrantRevision == grant, ct);
        var sync = await db.InboxSyncStates.AsNoTracking().SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);
        if (state is not { ConsentId: not null })
            return new(grant.Value, false, false, false, state?.LastCompleteAtUtc, state?.LastError);

        var waitingForSync = state.SyncId is null;
        var pending = !waitingForSync && state.SyncId != state.CompletedSyncId;
        var error = sync?.Status is InboxSyncStatus.Failed or InboxSyncStatus.Reconnect ? sync.LastError : null;
        if (error is null && pending && sync?.LastSuccessAtUtc is { } syncedAt)
        {
            error = await db.Jobs.Where(j => j.Kind == JobKind.TriageInbox && j.ConnectionAlias == alias
                    && j.CompletedAt > syncedAt)
                .OrderByDescending(j => j.CompletedAt).ThenByDescending(j => j.Sequence)
                .Select(j => j.Status == WorkItemStatus.Completed ? null : j.Message).FirstOrDefaultAsync(ct);
        }
        return new(grant.Value, true, waitingForSync, pending, state.LastCompleteAtUtc, error ?? state.SweepError ?? state.LastError);
    }

    public async Task<bool> SetConsentAsync(Guid owner, string alias, Guid disclosedGrant, bool enabled, CancellationToken ct)
    {
        await using var db = await owners.CreateDbContextAsync(owner, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
        if (await MailGrantAsync(db, alias, ct) != disclosedGrant) return false;
        var state = await db.InboxTriageStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);
        if (state is null)
        {
            if (!enabled) return true;
            state = new() { OwnerId = owner, MailboxAlias = alias };
            db.InboxTriageStates.Add(state);
        }
        if (state.GrantRevision != disclosedGrant)
        {
            state.GrantRevision = disclosedGrant;
            state.ConsentId = state.ReportId = null;
            state.LastCompleteAtUtc = state.ReportedAtUtc = null;
            state.Corrections = null;
            await db.InboxMessages.Where(m => m.MailboxAlias == alias && m.Triage != null)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.Triage, (string?)null)
                    .SetProperty(m => m.TriageStale, false)
                    .SetProperty(m => m.TriageNeedsYouGrant, (Guid?)null), ct);
        }
        if ((state.ConsentId is not null) == enabled) return true;

        state.ConsentId = enabled ? Guid.NewGuid() : null;
        state.SyncId = state.SweepId = state.CompletedSyncId = null;
        state.AfterThread = state.LastError = state.SweepError = null;
        state.Revision = Guid.NewGuid();
        if (enabled)
        {
            // Make the next scheduled Inbox sync due immediately; it takes the opt-in's full snapshot.
            await db.InboxSyncStates.Where(s => s.MailboxAlias == alias)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastAttemptAtUtc, (DateTimeOffset?)null), ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (enabled) signals.InboxSchedule.Pulse();
        changes.Publish(owner, ChangeTopic.Inbox(alias));
        return true;
    }

    public async Task<Guid?> PendingBackfillConsentAsync(Guid owner, string alias, CancellationToken ct)
    {
        await using var db = await owners.CreateDbContextAsync(owner, ct);
        var grant = await MailGrantAsync(db, alias, ct);
        return await db.InboxTriageStates.Where(s => s.MailboxAlias == alias && s.SyncId == null && s.GrantRevision == grant)
            .Select(s => s.ConsentId).SingleOrDefaultAsync(ct);
    }

    public async Task<(Guid? Consent, bool NeedsSnapshot)> SyncConsentAsync(Guid owner, string alias, Guid grant, CancellationToken ct)
    {
        await using var db = await owners.CreateDbContextAsync(owner, ct);
        var state = await db.InboxTriageStates.AsNoTracking().SingleOrDefaultAsync(s => s.MailboxAlias == alias
            && s.GrantRevision == grant && s.ConsentId != null, ct);
        return state is null ? (null, false) : (state.ConsentId, state.SyncId is null);
    }

    public async Task<IReadOnlyList<(Guid Owner, string Alias)>> ListPendingAsync(CancellationToken ct)
    {
        // Only schedule identifiers cross owner boundaries. Enqueue rechecks the current consent under the owner lock.
        await using var db = await contexts.CreateDbContextAsync(ct);
        var candidates = await Due(db, allOwners: true).Select(s => new { s.OwnerId, s.MailboxAlias }).ToArrayAsync(ct);
        return candidates.Select(s => (s.OwnerId, s.MailboxAlias)).ToArray();
    }

    internal static IQueryable<InboxTriageState> Due(TayOsDbContext db, bool allOwners = false)
    {
        var syncs = Scope(db.InboxSyncStates);
        var accounts = Scope(db.ConnectedAccounts);
        var jobs = Scope(db.Jobs);
        return Scope(db.InboxTriageStates).Where(s => s.ConsentId != null && s.SyncId != null && s.CompletedSyncId != s.SyncId
            && accounts.Any(a => a.OwnerId == s.OwnerId && a.ConnectionId == s.MailboxAlias && a.Revision == s.GrantRevision
                && (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0)
            && syncs.Any(sync => sync.OwnerId == s.OwnerId && sync.MailboxAlias == s.MailboxAlias
                && sync.Status == InboxSyncStatus.Succeeded
                && !jobs.Any(j => j.OwnerId == s.OwnerId && j.ConnectionAlias == s.MailboxAlias && j.Kind == JobKind.TriageInbox
                    && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running))
                && !jobs.Where(j => j.OwnerId == s.OwnerId && j.ConnectionAlias == s.MailboxAlias
                        && j.Kind == JobKind.TriageInbox && j.CompletedAt > sync.LastSuccessAtUtc)
                    .OrderByDescending(j => j.CompletedAt).ThenByDescending(j => j.Sequence)
                    .Take(1).Any(j => j.Status != WorkItemStatus.Completed)));

        IQueryable<T> Scope<T>(DbSet<T> set) where T : class => allOwners ? set.IgnoreQueryFilters() : set;
    }

    public async Task<TriageAttempt?> BeginAsync(JobLease lease, string alias, Guid consent, CancellationToken ct)
    {
        await using var db = await owners.CreateDbContextAsync(lease.OwnerId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, lease.OwnerId, ct);
        var state = await CheckAsync(db, lease, alias, consent, ct);
        if (state.SyncId is not { } sync || state.CompletedSyncId == sync) return null;
        state.SweepId ??= sync;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(state.GrantRevision, consent, state.SweepId.Value);
    }

    public async Task CheckAsync(JobLease lease, string alias, TriageAttempt attempt, CancellationToken ct)
    {
        await using var db = await owners.CreateDbContextAsync(lease.OwnerId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, lease.OwnerId, ct);
        await CheckAsync(db, lease, alias, attempt.Consent, ct, attempt);
        await tx.CommitAsync(ct);
    }

    public async Task<TriageThread?> ReadNextAsync(Guid owner, string alias, TriageAttempt attempt, CancellationToken ct)
    {
        await using var db = await owners.CreateDbContextAsync(owner, ct);
        var state = await db.InboxTriageStates.AsNoTracking().SingleOrDefaultAsync(s => s.MailboxAlias == alias
            && s.ConsentId == attempt.Consent && s.SweepId == attempt.Sweep, ct) ?? throw new InboxTriageSupersededException();
        var keys = db.InboxMessages.AsNoTracking().Where(m => m.MailboxAlias == alias)
            .Select(m => EF.Functions.Collate(m.ConversationId == null ? "m:" + m.ProviderMessageId : "t:" + m.ConversationId, "C"));
        if (state.AfterThread is { } after) keys = keys.Where(key => string.Compare(key, after) > 0);
        var key = await keys.Distinct().OrderBy(key => key).FirstOrDefaultAsync(ct);
        if (key is null) return null;
        var rows = await ThreadRows(db, alias, key).AsNoTracking().OrderBy(m => m.ProviderMessageId).ToArrayAsync(ct);
        return new(key, key[0] == 't' ? key[2..] : null, rows.Select(m =>
        {
            var saved = ReadTriage(cache, owner, m, attempt.Grant);
            return new TriageTarget(m.ProviderMessageId, m.ContentVersion, saved?.Fingerprint);
        }).ToArray());
    }

    public async Task SaveStepAsync(JobLease lease, string alias, TriageAttempt attempt, TriageThread? thread,
        IReadOnlyDictionary<string, SavedTriage>? results, string? error, CancellationToken ct)
    {
        var owner = lease.OwnerId;
        await using var db = await owners.CreateDbContextAsync(owner, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
        var state = await CheckAsync(db, lease, alias, attempt.Consent, ct, attempt);
        var now = clock.GetUtcNow();
        if (thread is null)
        {
            state.CompletedSyncId = attempt.Sweep;
            state.SweepId = null;
            state.AfterThread = null;
            state.LastError = state.SweepError;
            state.SweepError = null;
            if (state.LastError is null && attempt.Sweep == state.SyncId)
            {
                state.LastCompleteAtUtc = now;
                if (state.ReportId is null || !await db.InboxMessages.AnyAsync(m => m.MailboxAlias == alias, ct))
                    await StampReportAsync(db, state, lease.JobId, now, ct);
            }
        }
        else
        {
            var rows = await ThreadRows(db, alias, thread.Key).OrderBy(m => m.ProviderMessageId).ToArrayAsync(ct);
            if (!rows.Select(m => (m.ProviderMessageId, m.ContentVersion)).SequenceEqual(thread.Targets.Select(m => (m.Id, m.Version))))
                throw new InboxTriageChangedException();
            if (results is not null)
            {
                foreach (var row in rows)
                {
                    var value = results[row.ProviderMessageId];
                    row.Triage = cache.ForMailbox(owner, alias, "automatic-triage", row.ProviderMessageId)
                        .Protect(JsonSerializer.Serialize(value));
                    row.TriageStale = false;
                    row.TriageNeedsYouGrant = value.Section == BriefingSection.NeedsYou ? attempt.Grant : null;
                }
                await StampReportAsync(db, state, lease.JobId, now, ct);
            }
            else
            {
                var stale = error is not null;
                var changed = rows.Where(r => r.Triage != null && r.TriageStale != stale).ToArray();
                foreach (var row in changed) row.TriageStale = stale;
                if (changed.Length != 0) state.Revision = Guid.NewGuid();
            }
            state.AfterThread = thread.Key;
            state.SweepError ??= error;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        changes.Publish(owner, ChangeTopic.Inbox(alias));
    }

    private async Task StampReportAsync(TayOsDbContext db, InboxTriageState state, Guid jobId, DateTimeOffset now, CancellationToken ct)
    {
        if (state.ReportId is null)
        {
            var corrections = await InboxBriefingStore.ReadManualCorrectionsAsync(db, cache, state.MailboxAlias, state.GrantRevision, ct);
            if (corrections.Count != 0) SaveCorrections(cache, state, corrections);
        }
        state.ReportId = jobId;
        state.Revision = Guid.NewGuid();
        state.ReportedAtUtc = now;
    }

    private static IQueryable<InboxMessageRecord> ThreadRows(TayOsDbContext db, string alias, string key) =>
        key[0] == 't' ? db.InboxMessages.Where(m => m.MailboxAlias == alias && m.ConversationId == key.Substring(2))
            : db.InboxMessages.Where(m => m.MailboxAlias == alias && m.ConversationId == null && m.ProviderMessageId == key.Substring(2));

    internal static string ThreadKey(InboxMessageRecord row) =>
        row.ConversationId is { } thread ? "t:" + thread : "m:" + row.ProviderMessageId;

    private static async Task<InboxTriageState> CheckAsync(TayOsDbContext db, JobLease lease, string alias, Guid consent,
        CancellationToken ct, TriageAttempt? attempt = null)
    {
        var state = await db.InboxTriageStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias && s.ConsentId == consent, ct);
        if (state is null || await MailGrantAsync(db, alias, ct) != state.GrantRevision
            || attempt is { } fence && (state.GrantRevision != fence.Grant || state.SweepId != fence.Sweep))
            throw new InboxTriageSupersededException();
        if (await db.InboxSyncStates.AnyAsync(s => s.MailboxAlias == alias && s.Status == InboxSyncStatus.Reconnect, ct))
            throw new InboxTriageReconnectException();
        if (await lease.LockAsync(db, ct) != JobLeaseState.Held)
            throw new OperationCanceledException("This triage attempt is no longer active.", ct);
        return state;
    }

    internal static Task<Guid?> MailGrantAsync(TayOsDbContext db, string alias, CancellationToken ct) =>
        db.ConnectedAccounts.Where(a => a.ConnectionId == alias && (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0)
            .Select(a => (Guid?)a.Revision).SingleOrDefaultAsync(ct);

    internal static IQueryable<InboxTriageState> CurrentReports(TayOsDbContext db) =>
        db.InboxTriageStates.Where(s => s.ReportId != null && db.ConnectedAccounts.Any(a => a.ConnectionId == s.MailboxAlias
            && a.Revision == s.GrantRevision && (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0));

    internal static SavedTriage? ReadTriage(ProtectedCache cache, Guid owner, InboxMessageRecord row, Guid grant)
    {
        if (row.Triage is null || !ProtectedCache.TryUnprotect(cache.ForMailbox(owner, row.MailboxAlias,
            "automatic-triage", row.ProviderMessageId), row.Triage, out var json)) return null;
        return JsonSerializer.Deserialize<SavedTriage>(json!) is { } result && result.Grant == grant ? result : null;
    }

    internal static Dictionary<string, BriefingCorrection>? ReadCorrections(ProtectedCache cache, InboxTriageState state)
    {
        if (state.Corrections is null) return null;
        var protector = cache.ForMailbox(state.OwnerId, state.MailboxAlias, "triage-corrections");
        return JsonSerializer.Deserialize<Dictionary<string, BriefingCorrection>>(protector.Unprotect(state.Corrections));
    }

    internal static void SaveCorrections(ProtectedCache cache, InboxTriageState state, Dictionary<string, BriefingCorrection> corrections)
    {
        state.Corrections = cache.ForMailbox(state.OwnerId, state.MailboxAlias, "triage-corrections").Protect(JsonSerializer.Serialize(corrections));
        state.Revision = Guid.NewGuid();
    }
}
