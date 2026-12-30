using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Mail;

internal sealed record TriageAttempt(Guid Grant, Guid Consent, Guid Sweep);
internal sealed record SavedTriage(Guid Grant, int Version, string Fingerprint, BriefingSection Section,
    string Summary, string Why, string[] Actions)
{
    public string? FolderId { get; init; }
    public string? FolderName { get; init; }
}
internal sealed class InboxTriageNotDueException() : InvalidOperationException("This mailbox no longer needs automatic triage.");
internal sealed class InboxTriageSupersededException() : InvalidOperationException("Automatic triage consent or the mailbox connection changed.")
{
    internal const string ErrorCode = "triage_superseded";
}
internal sealed class InboxTriageChangedException() : InvalidOperationException("The Inbox changed during triage.");
internal sealed class InboxTriageReconnectException() : InvalidOperationException("Reconnect the mailbox in Accounts before triaging it.");

internal sealed class InboxTriageStore(ITayOsUser user, ProtectedCache cache, TimeProvider clock,
    MailPlatform platform, InboxTriageWake wake, IOwnerChangePublisher changes, IDatabaseTextQueries textQueries) : IInboxTriage
{
    public async Task<InboxTriageStatus?> StatusAsync(string alias, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var grant = await MailGrantAsync(db, platform, alias, ct);
        if (grant is null) return null;
        var state = await db.InboxTriageStates.AsNoTracking().SingleOrDefaultAsync(s => s.MailboxAlias == alias && s.GrantRevision == grant, ct);
        if (state is not { ConsentId: not null, ConsentVersion: InboxTriageState.CurrentConsentVersion })
            return new(grant.Value, false, false, false, state?.LastCompleteAtUtc, state?.LastError)
            {
                RequiresRenewal = state?.ConsentVersion is not (null or InboxTriageState.CurrentConsentVersion)
            };

        var sync = await db.InboxSyncStates.AsNoTracking().SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);
        var waitingForSync = state.SyncId is null;
        var pending = !waitingForSync && state.SyncId != state.CompletedSyncId;
        var error = sync?.Status is InboxSyncStatus.Failed or InboxSyncStatus.Reconnect ? sync.LastError : null;
        if (error is null && pending && sync?.LastSuccessAtUtc is { } syncedAt)
        {
            error = await platform.Jobs(db).Where(j => j.Kind == MailJobKinds.TriageInbox && j.ConnectionAlias == alias
                    && j.CompletedAt > syncedAt && j.Error != InboxTriageSupersededException.ErrorCode)
                .OrderByDescending(j => j.CompletedAt).ThenByDescending(j => j.Sequence)
                .Select(j => j.Status == WorkItemStatus.Completed ? null : j.Message).FirstOrDefaultAsync(ct);
        }
        return new(grant.Value, true, waitingForSync, pending, state.LastCompleteAtUtc, error ?? state.SweepError ?? state.LastError);
    }

    public async Task<bool> SetConsentAsync(string alias, Guid disclosedGrant, bool enabled, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var owner = db.RequiredOwnerId;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        if (await MailGrantAsync(db, platform, alias, ct) != disclosedGrant) return false;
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
            state.ConsentVersion = null;
            state.LastCompleteAtUtc = state.ReportedAtUtc = null;
            state.Corrections = null;
            await db.InboxMessages.Where(m => m.MailboxAlias == alias && m.Triage != null)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.Triage, (string?)null)
                    .SetProperty(m => m.TriageStale, false)
                    .SetProperty(m => m.TriageNeedsYouGrant, (Guid?)null), ct);
        }
        if (enabled
            ? state is { ConsentId: not null, ConsentVersion: InboxTriageState.CurrentConsentVersion }
            : state is { ConsentId: null, ConsentVersion: null }) return true;

        state.ConsentId = enabled ? Guid.NewGuid() : null;
        state.ConsentVersion = enabled ? InboxTriageState.CurrentConsentVersion : null;
        state.SyncId = state.SweepId = state.CompletedSyncId = null;
        state.AfterThread = state.LastError = state.SweepError = null;
        state.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (enabled) wake.Pulse();
        changes.Publish(owner, MailChangeTopics.Inbox(alias));
        return true;
    }

    public async Task<Guid?> PendingBackfillConsentAsync(string alias, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var grant = await MailGrantAsync(db, platform, alias, ct);
        return await Consented(db.InboxTriageStates).Where(s => s.MailboxAlias == alias && s.SyncId == null && s.GrantRevision == grant)
            .Select(s => s.ConsentId).SingleOrDefaultAsync(ct);
    }

    internal static async Task<(Guid? Consent, bool NeedsSnapshot)> SyncConsentAsync(ITayOsUser user, string alias, Guid grant, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var state = await Consented(db.InboxTriageStates).AsNoTracking().SingleOrDefaultAsync(s => s.MailboxAlias == alias
            && s.GrantRevision == grant, ct);
        return state is null ? (null, false) : (state.ConsentId, state.SyncId is null);
    }

    private static IQueryable<InboxTriageState> Consented(IQueryable<InboxTriageState> states) =>
        states.Where(s => s.ConsentId != null && s.ConsentVersion == InboxTriageState.CurrentConsentVersion);

    internal static async Task<Guid?> ReadCurrentConsentAsync(TayOsDbContextBase db, MailPlatform platform, string alias, CancellationToken ct)
    {
        var grant = await MailGrantAsync(db, platform, alias, ct);
        return await Consented(db.InboxTriageStates).Where(s => s.MailboxAlias == alias && s.GrantRevision == grant)
            .Select(s => s.ConsentId).SingleOrDefaultAsync(ct);
    }

    /// <summary>The mailboxes due for automatic triage: the owner's, or every owner's on a system context.</summary>
    internal static IQueryable<InboxTriageState> Due(TayOsDbContextBase db, MailPlatform platform)
    {
        var system = db.CurrentOwnerId is null;
        return Due(system ? db.InboxTriageStates.IgnoreQueryFilters() : db.InboxTriageStates,
            system ? db.InboxSyncStates.IgnoreQueryFilters() : db.InboxSyncStates, platform.Accounts(db), platform.Jobs(db));
    }

    private static IQueryable<InboxTriageState> Due(IQueryable<InboxTriageState> states, IQueryable<InboxSyncState> syncs,
        IQueryable<ConnectedAccountState> accounts, IQueryable<JobState> jobs) =>
        Consented(states).Where(s => s.SyncId != null && s.CompletedSyncId != s.SyncId
            && accounts.Any(a => a.OwnerId == s.OwnerId && a.Alias == s.MailboxAlias && a.Revision == s.GrantRevision
                && (a.Access & ConnectedAccountAccess.MailRead) != 0)
            && syncs.Any(sync => sync.OwnerId == s.OwnerId && sync.MailboxAlias == s.MailboxAlias
                && sync.Status == InboxSyncStatus.Succeeded
                && !jobs.Any(j => j.OwnerId == s.OwnerId && j.ConnectionAlias == s.MailboxAlias && j.Kind == MailJobKinds.TriageInbox
                    && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running))
                && !jobs.Where(j => j.OwnerId == s.OwnerId && j.ConnectionAlias == s.MailboxAlias
                        && j.Kind == MailJobKinds.TriageInbox && j.CompletedAt > sync.LastSuccessAtUtc
                        && j.Error != InboxTriageSupersededException.ErrorCode)
                    .OrderByDescending(j => j.CompletedAt).ThenByDescending(j => j.Sequence)
                    .Take(1).Any(j => j.Status != WorkItemStatus.Completed)));

    public async Task<TriageAttempt?> BeginAsync(JobLease lease, string alias, Guid consent, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var state = await CheckAsync(db, lease, alias, consent, ct);
        if (state.SyncId is not { } sync || state.CompletedSyncId == sync) return null;
        state.SweepId ??= sync;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(state.GrantRevision, consent, state.SweepId.Value);
    }

    public async Task CheckAsync(JobLease lease, string alias, TriageAttempt attempt, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        await CheckAsync(db, lease, alias, attempt.Consent, ct, attempt);
        await tx.CommitAsync(ct);
    }

    public async Task<TriageThread?> ReadNextAsync(string alias, TriageAttempt attempt, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var owner = db.RequiredOwnerId;
        var state = await Consented(db.InboxTriageStates).AsNoTracking().SingleOrDefaultAsync(s => s.MailboxAlias == alias
            && s.ConsentId == attempt.Consent && s.SweepId == attempt.Sweep, ct) ?? throw new InboxTriageSupersededException();
        var keys = textQueries.CollateStableKeys(db.InboxMessages.AsNoTracking().Where(m => m.MailboxAlias == alias)
            .Select(m => m.ConversationId == null ? "m:" + m.ProviderMessageId : "t:" + m.ConversationId));
        if (state.AfterThread is { } after) keys = keys.Where(key => string.Compare(key, after) > 0);
        var key = await keys.Distinct().OrderBy(key => key).FirstOrDefaultAsync(ct);
        if (key is null) return null;
        var rows = await ThreadRows(db, alias, key).AsNoTracking().OrderBy(m => m.ProviderMessageId).ToArrayAsync(ct);
        return new(key, key[0] == 't' ? key[2..] : null, rows.Select(m =>
        {
            var saved = ReadTriage(cache, owner, m.MailboxAlias, m.ProviderMessageId, m.Triage, attempt.Grant);
            return new TriageTarget(m.ProviderMessageId, m.ContentVersion, saved?.Fingerprint)
                { FolderId = m.FolderId, FolderName = m.FolderName };
        }).ToArray());
    }

    public async Task SaveStepAsync(JobLease lease, string alias, TriageAttempt attempt, TriageThread? thread,
        IReadOnlyDictionary<string, SavedTriage>? results, string? error, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var owner = db.RequiredOwnerId;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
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
            if (!rows.Select(m => (m.ProviderMessageId, m.ContentVersion, m.FolderId, m.FolderName))
                .SequenceEqual(thread.Targets.Select(m => (m.Id, m.Version, m.FolderId, m.FolderName))))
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
        changes.Publish(owner, MailChangeTopics.Inbox(alias));
    }

    private async Task StampReportAsync(TayOsDbContextBase db, InboxTriageState state, Guid jobId, DateTimeOffset now, CancellationToken ct)
    {
        if (state.ReportId is null)
        {
            var corrections = await InboxBriefingStore.ReadManualCorrectionsAsync(db, platform, state.MailboxAlias, state.GrantRevision, ct);
            if (corrections.Count != 0) SaveCorrections(cache, state, corrections);
        }
        state.ReportId = jobId;
        state.Revision = Guid.NewGuid();
        state.ReportedAtUtc = now;
    }

    private static IQueryable<InboxMessageRecord> ThreadRows(TayOsDbContextBase db, string alias, string key) =>
        key[0] == 't' ? db.InboxMessages.Where(m => m.MailboxAlias == alias && m.ConversationId == key.Substring(2))
            : db.InboxMessages.Where(m => m.MailboxAlias == alias && m.ConversationId == null && m.ProviderMessageId == key.Substring(2));

    internal static string ThreadKey(InboxMessageRecord row) =>
        row.ConversationId is { } thread ? "t:" + thread : "m:" + row.ProviderMessageId;

    internal static async Task InvalidateAsync(TayOsDbContextBase db, ProtectedCache cache, InboxTriageState state,
        IReadOnlySet<string> changedThreads, IReadOnlyCollection<InboxMessageRecord> removed, CancellationToken ct)
    {
        if (changedThreads.Count > 0)
        {
            var keys = changedThreads.ToArray();
            var members = await db.InboxMessages.Where(m => m.MailboxAlias == state.MailboxAlias && m.Triage != null
                && keys.Contains(m.ConversationId == null ? "m:" + m.ProviderMessageId : "t:" + m.ConversationId))
                .ToArrayAsync(ct);
            foreach (var row in members)
            {
                if (db.Entry(row).State != EntityState.Deleted) row.TriageStale = true;
            }
            if (state.ReportId is not null) state.Revision = Guid.NewGuid();
        }
        if (removed.Count > 0 && ReadCorrections(cache, state) is { } corrections)
        {
            foreach (var row in removed) corrections.Remove(row.ProviderMessageId);
            SaveCorrections(cache, state, corrections);
        }
    }

    private async Task<InboxTriageState> CheckAsync(TayOsDbContextBase db, JobLease lease, string alias, Guid consent,
        CancellationToken ct, TriageAttempt? attempt = null)
    {
        var state = await Consented(db.InboxTriageStates).SingleOrDefaultAsync(s => s.MailboxAlias == alias && s.ConsentId == consent, ct);
        if (state is null || await MailGrantAsync(db, platform, alias, ct) != state.GrantRevision
            || attempt is { } fence && (state.GrantRevision != fence.Grant || state.SweepId != fence.Sweep))
            throw new InboxTriageSupersededException();
        if (await db.InboxSyncStates.AnyAsync(s => s.MailboxAlias == alias && s.Status == InboxSyncStatus.Reconnect, ct))
            throw new InboxTriageReconnectException();
        if (await platform.LockAsync(lease, db, ct) != JobLeaseState.Held)
            throw new OperationCanceledException("This triage attempt is no longer active.", ct);
        return state;
    }

    internal static Task<Guid?> MailGrantAsync(TayOsDbContextBase db, MailPlatform platform, string alias, CancellationToken ct) =>
        platform.Mailboxes(db).Where(a => a.Alias == alias).Select(a => (Guid?)a.Revision).SingleOrDefaultAsync(ct);

    internal static IQueryable<InboxTriageState> CurrentReports(TayOsDbContextBase db, MailPlatform platform)
    {
        var mailboxes = platform.Mailboxes(db);
        return db.InboxTriageStates.Where(s => s.ReportId != null
            && mailboxes.Any(a => a.Alias == s.MailboxAlias && a.Revision == s.GrantRevision));
    }

    internal static SavedTriage? ReadTriage(ProtectedCache cache, Guid owner, string alias, string messageId, string? triage, Guid grant)
    {
        if (triage is null || !ProtectedCache.TryUnprotect(cache.ForMailbox(owner, alias,
            "automatic-triage", messageId), triage, out var json)) return null;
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
