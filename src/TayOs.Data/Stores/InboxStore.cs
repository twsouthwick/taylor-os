using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal enum InboxGroup { NeedsYou, SuggestedCleanup, LeftAlone }

internal sealed record InboxMailboxView(
    string Alias, string Provider, string DisplayName, InboxSyncStatus Status,
    DateTimeOffset? LastSuccessAtUtc, DateTimeOffset? LastAttemptAtUtc, string? LastError, bool CleanupEnabled = false);

internal sealed record InboxMessageView(
    string MailboxAlias, string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc, bool IsRead,
    DateTimeOffset? HandledAtUtc, MailCategory? Attention, MailSuggestion? Suggestion, string? Rationale, int ThreadCount = 1,
    SenderKeep SenderKeep = SenderKeep.None)
{
    public int ContentVersion { get; init; }

    public InboxGroup Group => HandledAtUtc is not null ? InboxGroup.LeftAlone
        : NeedsAttention(Attention) ? InboxGroup.NeedsYou
        : Attention == MailCategory.NotForMe ? InboxGroup.LeftAlone
        : SenderKeep != SenderKeep.None ? InboxGroup.LeftAlone
        : Suggestion is MailSuggestion.Archive or MailSuggestion.Delete ? InboxGroup.SuggestedCleanup
        : InboxGroup.LeftAlone;

    public string StatusLabel => HandledAtUtc is not null ? "Handled"
        : Attention == MailCategory.NotForMe ? "Not for me"
        : Attention is null ? "Not classified yet"
        : Group switch
        {
            InboxGroup.NeedsYou => Attention switch
            {
                MailCategory.Reply => "Reply",
                MailCategory.TakeAction => "Take action",
                MailCategory.Verify => "Verify",
                MailCategory.NeedsMe => "Needs me",
                _ => "Read"
            },
            InboxGroup.SuggestedCleanup => Suggestion == MailSuggestion.Delete ? "Suggested: delete" : "Suggested: archive",
            _ => SenderKeep != SenderKeep.None ? "Kept" : "Left alone"
        };

    /// <summary>Why a message in Left alone isn't suggested for cleanup; null in the other groups.</summary>
    public string? LeftAloneReason => Group != InboxGroup.LeftAlone ? null
        : HandledAtUtc is not null ? "You marked this handled in Taylor OS."
        : Attention == MailCategory.NotForMe ? "You marked this as not for you."
        : Attention is null ? "Not classified yet. Classify with Copilot to get suggestions."
        : SenderKeep == SenderKeep.Always ? "You chose to always keep mail from this sender in this mailbox."
        : SenderKeep == SenderKeep.Learned ? "Taylor OS learned to keep this sender because you declined its cleanup before."
        : "Copilot suggested keeping it.";

    internal static bool NeedsAttention(MailCategory? attention) => attention is not (null or MailCategory.None or MailCategory.NotForMe);
}

/// <summary>Whether a keep rule protects the sender's mail in its mailbox.</summary>
internal enum SenderKeep { None, Always, Learned }

internal enum InboxSort { Newest, Oldest, Sender, Subject }

/// <summary>
/// Mail tab filters. They run in the database before each group is limited, so every saved message stays
/// reachable; raise a group's limit to page through older items.
/// </summary>
internal sealed record InboxQuery(
    string? Mailbox = null, string? Search = null, bool UnreadOnly = false, InboxSort Sort = InboxSort.Newest,
    IReadOnlyDictionary<InboxGroup, int>? Limits = null)
{
    public const int PageSize = 50;
    public int LimitFor(InboxGroup group) => Math.Clamp(Limits?.GetValueOrDefault(group, PageSize) ?? PageSize, 1, 10_000);
}

internal sealed record InboxGroupPage(InboxGroup Group, int Total, IReadOnlyList<InboxMessageView> Messages)
{
    public bool HasMore => Messages.Count < Total;
}

internal sealed record InboxToday(IReadOnlyList<InboxMailboxView> Mailboxes, InboxGroupPage NeedsYou);

internal enum InboxDisposition { Handled, NotForMe, NeedsMe }

internal sealed record InboxAttentionUndo(string Alias, string MessageId, int ContentVersion, Guid GrantRevision,
    InboxDisposition Disposition, DateTimeOffset ChangedAt, MailCategory? Attention, DateTimeOffset? ClassifiedAt);

internal sealed class EffectiveInboxAttention
{
    public required InboxMessageRecord Message { get; init; }
    public MailCategory? Category { get; init; }
    public bool Automatic { get; init; }
}

internal sealed record InboxOverview(IReadOnlyList<InboxMailboxView> Mailboxes, IReadOnlyList<InboxGroupPage> Groups, int NeedsYouTotal)
{
    public static InboxOverview Empty { get; } = new([], [], 0);
    public IReadOnlyList<InboxMessageView> Messages => Groups.SelectMany(g => g.Messages).ToList();
    public InboxGroupPage Group(InboxGroup group) => Groups.FirstOrDefault(g => g.Group == group) ?? new(group, 0, []);
}

/// <summary>
/// Binds Inbox writes to the grant and job attempt that produced them. A write commits only while the
/// connection still has <see cref="GrantRevision"/> (when set) and the attempt still holds its lease.
/// </summary>
internal sealed record InboxWriteFence(Guid? GrantRevision, JobLease Lease);

internal enum InboxWriteResult { Saved, ConnectionChanged, CancelRequested, LeaseLost }

internal sealed record InboxApplyResult(InboxWriteResult Result, int Added = 0, int Updated = 0, int Removed = 0);

/// <summary>Changes read from the provider in one sync, applied atomically.</summary>
internal sealed record InboxSyncBatch(
    IReadOnlyCollection<InboxMessage> Upserts, IReadOnlyCollection<string> Removed, bool IsFullSnapshot, string Cursor, bool CursorReset)
{
    public Guid? TriageConsentId { get; init; }
}

internal interface IInboxStore
{
    Task<InboxOverview> GetOverviewAsync(Guid ownerId, InboxQuery query, CancellationToken ct);
    Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct);
    Task<string?> GetCursorAsync(Guid ownerId, string alias, CancellationToken ct);
    Task<InboxApplyResult> ApplyAsync(Guid ownerId, string alias, InboxSyncBatch batch, InboxWriteFence fence, CancellationToken ct);
    Task<bool> RecordFailureAsync(Guid ownerId, string alias, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct, bool onlyIfCancelRequested = false);
}

/// <summary>A mailbox that synced threads can come from, with what Taylor OS knows about its connection.</summary>
internal sealed record InboxThreadConnection(string Alias, string Provider, bool IsConnected, bool NeedsReconnect,
    string? DisplayName, DateTimeOffset? LastSyncedAtUtc);

/// <summary>One synced Inbox message's thread facts. No preview text; that is read with <see cref="IInboxThreadIndex.ReadPreviewsAsync"/>.</summary>
internal sealed record InboxThreadMessage(
    string MailboxAlias, string? ConversationId, string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc,
    bool NeedsYou);

/// <summary>The decrypted, synced preview of one message.</summary>
internal sealed record InboxThreadPreview(string MailboxAlias, string MessageId, string Preview);

/// <summary>Owner-scoped, read-only thread facts for <see cref="InboxMessageThreadSource"/>.</summary>
internal interface IInboxThreadIndex
{
    Task<IReadOnlyList<InboxThreadConnection>> ListThreadConnectionsAsync(Guid ownerId, CancellationToken ct);

    /// <summary>
    /// Lists synced messages on one connection (or all when null). With <paramref name="activeSince"/>, only messages
    /// of threads with a message received at or after it, including that thread's older messages.
    /// </summary>
    Task<IReadOnlyList<InboxThreadMessage>> ListThreadMessagesAsync(Guid ownerId, string? connectionAlias,
        DateTimeOffset? activeSince, CancellationToken ct);

    /// <summary>Reads the owner's synced previews for the given messages in one query. Missing messages are omitted.</summary>
    Task<IReadOnlyList<InboxThreadPreview>> ReadPreviewsAsync(Guid ownerId,
        IReadOnlyCollection<(string MailboxAlias, string MessageId)> messages, CancellationToken ct);
}

/// <summary>
/// The owner's local Inbox copy. It also feeds Copilot classification (<see cref="IMailContentSource"/>) and
/// stores its results (<see cref="IMailClassificationStore"/>); neither reaches the provider.
/// </summary>
internal sealed class InboxStore(OwnerScopedDbContextFactory contexts, TimeProvider time, ProtectedCache cache)
    : IInboxStore, IMailContentSource, IMailClassificationStore, IInboxThreadIndex
{
    public Task<InboxOverview> GetOverviewAsync(Guid ownerId, CancellationToken ct) => GetOverviewAsync(ownerId, new InboxQuery(), ct);

    public async Task<InboxOverview> GetOverviewAsync(Guid ownerId, InboxQuery query, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await InboxBriefingStore.ReconcileLegacyCorrectionsAsync(db, ownerId, cache, time, null, ct);
        var mailboxes = await ReadMailboxesAsync(db, ct);
        var filtered = db.InboxMessages.AsNoTracking();
        if (!string.IsNullOrEmpty(query.Mailbox))
        {
            filtered = filtered.Where(m => m.MailboxAlias == query.Mailbox);
        }
        if (query.UnreadOnly)
        {
            filtered = filtered.Where(m => !m.IsRead);
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var pattern = "%" + EscapeLike(query.Search.Trim()) + "%";
            filtered = filtered.Where(m => EF.Functions.ILike(m.Sender, pattern, "\\") || EF.Functions.ILike(m.Subject, pattern, "\\"));
        }

        List<InboxGroupPage> groups = [];
        foreach (var group in Enum.GetValues<InboxGroup>())
        {
            groups.Add(await ReadGroupAsync(ownerId, db, filtered, group, query.Sort, query.LimitFor(group), ct));
        }
        var needsYou = await InGroup(db, db.InboxMessages, InboxGroup.NeedsYou).CountAsync(ct);
        return new InboxOverview(mailboxes, groups, needsYou);
    }

    public async Task<InboxToday> GetTodayAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await InboxBriefingStore.ReconcileLegacyCorrectionsAsync(db, ownerId, cache, time, null, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var mailboxes = await ReadMailboxesAsync(db, ct, requireMail: true);
        var aliases = mailboxes.Select(mailbox => mailbox.Alias).ToArray();
        var messages = db.InboxMessages.AsNoTracking().Where(message => aliases.Contains(message.MailboxAlias));
        var needsYou = await ReadGroupAsync(ownerId, db, messages, InboxGroup.NeedsYou, InboxSort.Newest, InboxQuery.PageSize, ct);
        await transaction.CommitAsync(ct);
        return new InboxToday(mailboxes, needsYou);
    }

    internal static async Task<IReadOnlyList<InboxMailboxView>> ReadMailboxesAsync(TayOsDbContext db, CancellationToken ct,
        bool requireMail = false)
    {
        var mailboxes = await db.ConnectedAccounts.AsNoTracking()
            .Where(a => !requireMail || (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0)
            .OrderBy(a => a.Provider).ThenBy(a => a.Mailbox.DisplayName).ThenBy(a => a.ConnectionId)
            .Select(a => new { a.ConnectionId, a.Provider, a.Mailbox.DisplayName, a.CleanupEnabled })
            .ToListAsync(ct);
        var states = await db.InboxSyncStates.AsNoTracking().ToDictionaryAsync(s => s.MailboxAlias, ct);
        return mailboxes.Select(a =>
        {
            states.TryGetValue(a.ConnectionId, out var state);
            return new InboxMailboxView(a.ConnectionId, a.Provider, a.DisplayName ?? "Connected account",
                state?.Status ?? InboxSyncStatus.NeverSynced, state?.LastSuccessAtUtc, state?.LastAttemptAtUtc, state?.LastError,
                a.CleanupEnabled);
        }).ToList();
    }

    private async Task<InboxGroupPage> ReadGroupAsync(Guid ownerId, TayOsDbContext db,
        IQueryable<InboxMessageRecord> messages, InboxGroup group,
        InboxSort sort, int limit, CancellationToken ct)
    {
        var all = db.InboxMessages;
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var inGroup = InGroup(db, messages, group);
        var total = await inGroup.CountAsync(ct);
        var storedPage = await WithEffectiveAttention(db, Sort(inGroup, sort).Take(limit))
            .Select(row => new InboxMessageView(row.Message.MailboxAlias, row.Message.ProviderMessageId, row.Message.Sender,
                row.Message.Subject, row.Message.ReceivedAtUtc, row.Message.IsRead, row.Message.HandledAtUtc, row.Category,
                row.Automatic && row.Message.TriageStale ? null : row.Message.Suggestion,
                row.Automatic ? null : row.Message.ClassificationRationale,
                // Counts the synced messages in this message's thread, so the tab can offer a thread summary.
                row.Message.ConversationId == null ? 1 : all.Count(o => o.MailboxAlias == row.Message.MailboxAlias
                    && o.ConversationId == row.Message.ConversationId),
                keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey && p.KeepAlways) ? SenderKeep.Always
                    : keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey) ? SenderKeep.Learned
                    : SenderKeep.None) { ContentVersion = row.Message.ContentVersion })
            .ToListAsync(ct);
        var page = storedPage.Select(m => m.Attention == MailCategory.NeedsMe
            ? m with { Rationale = "You marked this as needing you." }
            : m.Rationale is null ? m : m with
        {
            // An unreadable explanation affects only this message; its suggestion is still shown.
            Rationale = ProtectedCache.TryUnprotect(cache.ForMailbox(ownerId, m.MailboxAlias, "rationale", m.MessageId),
                m.Rationale, out var rationale) ? rationale : UnreadableRationale
        }).ToList();
        return new InboxGroupPage(group, total, page);
    }

    // Mirrors InboxMessageView.Group so grouping, counting and paging happen in the database. A keep rule moves a sender's
    // suggested cleanup to Left alone, but never hides mail that needs the owner.
    private static IQueryable<InboxMessageRecord> InGroup(TayOsDbContext db, IQueryable<InboxMessageRecord> messages, InboxGroup group)
    {
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var rows = WithEffectiveAttention(db, messages);
        return (group switch
        {
            InboxGroup.NeedsYou => rows.Where(row => row.Message.HandledAtUtc == null && row.Category != null
                && row.Category != MailCategory.None && row.Category != MailCategory.NotForMe),
            InboxGroup.SuggestedCleanup => rows.Where(row => row.Message.HandledAtUtc == null
                && (row.Category == null || row.Category == MailCategory.None)
                && (!row.Automatic || !row.Message.TriageStale)
                && (row.Message.Suggestion == MailSuggestion.Archive || row.Message.Suggestion == MailSuggestion.Delete)
                && !keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey)),
            _ => rows.Where(row => row.Message.HandledAtUtc != null || row.Category == MailCategory.NotForMe
                || ((row.Category == null || row.Category == MailCategory.None)
                    && ((row.Automatic && row.Message.TriageStale)
                        || row.Message.Suggestion == null || (row.Message.Suggestion != MailSuggestion.Archive
                        && row.Message.Suggestion != MailSuggestion.Delete)
                        || keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey))))
        }).Select(row => row.Message);
    }

    internal static IQueryable<EffectiveInboxAttention> WithEffectiveAttention(TayOsDbContext db, IQueryable<InboxMessageRecord> messages)
    {
        var current = InboxTriageStore.CurrentReports(db).Select(s => s.MailboxAlias);
        return messages.Select(m => new { Message = m, Automatic = m.Triage != null && current.Contains(m.MailboxAlias) })
            .Select(row => new EffectiveInboxAttention
            {
                Message = row.Message,
                Automatic = row.Automatic,
                Category = !row.Automatic || row.Message.Attention == MailCategory.NeedsMe || row.Message.Attention == MailCategory.NotForMe
                    ? row.Message.Attention : row.Message.TriageNeedsYouGrant != null ? MailCategory.Read : MailCategory.None
            });
    }

    private static IQueryable<InboxMessageRecord> Sort(IQueryable<InboxMessageRecord> messages, InboxSort sort) => (sort switch
    {
        InboxSort.Oldest => messages.OrderBy(m => m.ReceivedAtUtc),
        InboxSort.Sender => messages.OrderBy(m => m.Sender).ThenByDescending(m => m.ReceivedAtUtc),
        InboxSort.Subject => messages.OrderBy(m => m.Subject).ThenByDescending(m => m.ReceivedAtUtc),
        _ => messages.OrderByDescending(m => m.ReceivedAtUtc)
    }).ThenBy(m => m.MailboxAlias).ThenBy(m => m.ProviderMessageId);

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>
    /// Returns the saved cursor, or null when there is none or it can't be decrypted. Null makes the sync take a full
    /// snapshot, which replaces the cursor and previews only if <see cref="ApplyAsync"/> passes its write checks.
    /// </summary>
    public async Task<string?> GetCursorAsync(Guid ownerId, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var stored = await db.InboxSyncStates.Where(s => s.MailboxAlias == alias).Select(s => s.Cursor).SingleOrDefaultAsync(ct);
        return stored is not null && ProtectedCache.TryUnprotect(cache.ForMailbox(ownerId, alias, "cursor"), stored, out var cursor)
            ? cursor
            : null;
    }

    /// <summary>
    /// Applies one complete sync in a single transaction, so a failed read never leaves a partial snapshot.
    /// Nothing is written unless <paramref name="fence"/> still holds.
    /// </summary>
    public async Task<InboxApplyResult> ApplyAsync(Guid ownerId, string alias, InboxSyncBatch batch, InboxWriteFence fence, CancellationToken ct)
    {
        if (!IsOwnedBy(fence, ownerId))
        {
            return new InboxApplyResult(InboxWriteResult.LeaseLost);
        }

        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await CheckFenceAsync(db, ownerId, alias, fence, ct);
        if (fenced != InboxWriteResult.Saved)
        {
            return new InboxApplyResult(fenced);
        }

        var now = time.GetUtcNow();
        var state = await GetOrAddStateAsync(db, ownerId, alias, ct);
        var existing = await db.InboxMessages.Where(m => m.MailboxAlias == alias)
            .ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);
        var triage = await db.InboxTriageStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias
            && s.GrantRevision == fence.GrantRevision, ct);

        var changedThreads = new HashSet<string>(StringComparer.Ordinal);
        int added = 0, updated = 0, removed = 0;
        foreach (var message in batch.Upserts)
        {
            var snippet = cache.ForMailbox(ownerId, alias, "preview", message.Id);
            if (existing.TryGetValue(message.Id, out var record))
            {
                var before = (record.ContentVersion, InboxTriageStore.ThreadKey(record));
                if (Merge(record, message, snippet, now, preserveDisposition: triage?.ReportId is not null && record.Triage is not null))
                {
                    updated++;
                    var after = (record.ContentVersion, InboxTriageStore.ThreadKey(record));
                    if (before != after)
                    {
                        changedThreads.Add(before.Item2);
                        changedThreads.Add(after.Item2);
                    }
                }
            }
            else
            {
                var created = Create(ownerId, alias, message, snippet, now);
                db.InboxMessages.Add(created);
                existing.Add(message.Id, created);
                changedThreads.Add(InboxTriageStore.ThreadKey(created));
                added++;
            }
        }

        var keep = batch.IsFullSnapshot ? batch.Upserts.Select(m => m.Id).ToHashSet(StringComparer.Ordinal) : null;
        foreach (var (id, record) in existing)
        {
            if (batch.Removed.Contains(id) || (keep is not null && !keep.Contains(id)))
            {
                db.InboxMessages.Remove(record);
                changedThreads.Add(InboxTriageStore.ThreadKey(record));
                removed++;
            }
        }

        state.Cursor = cache.ForMailbox(ownerId, alias, "cursor").Protect(batch.Cursor);
        state.Status = InboxSyncStatus.Succeeded;
        state.LastAttemptAtUtc = now;
        state.LastSuccessAtUtc = now;
        state.LastError = null;
        if (batch.CursorReset)
        {
            state.CursorResets++;
        }

        if (triage is not null)
        {
            if (batch.TriageConsentId is { } consent && triage.ConsentId == consent && (triage.SyncId is not null || batch.IsFullSnapshot))
            {
                // An empty Inbox delta can still hide a changed sent or archived message in one of its conversations.
                triage.SyncId = Guid.NewGuid();
            }
            if (changedThreads.Count > 0)
            {
                foreach (var row in existing.Values.Where(r => r.Triage != null && changedThreads.Contains(InboxTriageStore.ThreadKey(r))))
                {
                    if (db.Entry(row).State != EntityState.Deleted) row.TriageStale = true;
                }
                if (triage.ReportId is not null) triage.Revision = Guid.NewGuid();
            }
            if (removed > 0 && InboxTriageStore.ReadCorrections(cache, triage) is { } corrections)
            {
                foreach (var entry in db.ChangeTracker.Entries<InboxMessageRecord>().Where(e => e.State == EntityState.Deleted))
                    corrections.Remove(entry.Entity.ProviderMessageId);
                InboxTriageStore.SaveCorrections(cache, triage, corrections);
            }
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new InboxApplyResult(InboxWriteResult.Saved, added, updated, removed);
    }

    /// <summary>
    /// Records a failed or cancelled refresh. Messages and the cursor stay as they were. A failure from a
    /// superseded grant or an attempt that lost its lease is discarded, so it can't hide a newer state.
    /// With <paramref name="onlyIfCancelRequested"/>, it records only when the owner cancelled this attempt.
    /// </summary>
    public async Task<bool> RecordFailureAsync(Guid ownerId, string alias, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct, bool onlyIfCancelRequested = false)
    {
        if (!IsOwnedBy(fence, ownerId))
        {
            return false;
        }

        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await CheckFenceAsync(db, ownerId, alias, fence, ct);
        if (!CanRecordFailure(fenced, onlyIfCancelRequested))
        {
            return false;
        }

        var state = await GetOrAddStateAsync(db, ownerId, alias, ct);
        state.Status = status;
        state.LastAttemptAtUtc = time.GetUtcNow();
        state.LastError = error.Length > 256 ? error[..256] : error;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    // Takes the owner lock that reconnect also takes, then this attempt's job lease, so neither can change
    // until the write commits.
    private static async Task<InboxWriteResult> CheckFenceAsync(TayOsDbContext db, Guid ownerId, string alias, InboxWriteFence fence,
        CancellationToken ct)
    {
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var current = fence.GrantRevision is { } revision
            ? await db.ConnectedAccounts.AnyAsync(a => a.ConnectionId == alias && a.Revision == revision, ct)
            : await db.MailboxAccounts.AnyAsync(a => a.Alias == alias, ct);
        return FenceResult(current, current ? await fence.Lease.LockAsync(db, ct) : JobLeaseState.Lost);
    }

    /// <summary>A fence binds one owner's job lease; it never authorizes a write for another owner.</summary>
    internal static bool IsOwnedBy(InboxWriteFence fence, Guid ownerId) => fence.Lease.OwnerId == ownerId;

    /// <summary>A superseded grant takes precedence over the lease state: its reads must not be applied.</summary>
    internal static InboxWriteResult FenceResult(bool grantIsCurrent, JobLeaseState lease) =>
        !grantIsCurrent ? InboxWriteResult.ConnectionChanged
        : lease switch
        {
            JobLeaseState.Held => InboxWriteResult.Saved,
            JobLeaseState.CancelRequested => InboxWriteResult.CancelRequested,
            _ => InboxWriteResult.LeaseLost
        };

    internal static bool CanRecordFailure(InboxWriteResult fenced, bool onlyIfCancelRequested) =>
        fenced is not (InboxWriteResult.ConnectionChanged or InboxWriteResult.LeaseLost)
        && (!onlyIfCancelRequested || fenced == InboxWriteResult.CancelRequested);

    /// <summary>Marks or unmarks a message as handled. This is Taylor OS state only and never reaches the provider.</summary>
    public async Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await InboxBriefingStore.ReconcileLegacyCorrectionsAsync(db, ownerId, cache, time, alias, ct);
        DateTimeOffset? value = handled ? time.GetUtcNow() : null;
        return await db.InboxMessages.Where(m => m.MailboxAlias == alias && m.ProviderMessageId == messageId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.HandledAtUtc, value), ct) == 1;
    }

    public async Task<InboxAttentionUndo?> DismissAsync(Guid ownerId, string alias, string messageId, int contentVersion,
        InboxDisposition disposition, CancellationToken ct)
    {
        if (disposition is not (InboxDisposition.Handled or InboxDisposition.NotForMe))
        {
            throw new ArgumentOutOfRangeException(nameof(disposition));
        }

        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var grant = await db.ConnectedAccounts.Where(a => a.ConnectionId == alias && (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0)
            .Select(a => (Guid?)a.Revision).SingleOrDefaultAsync(ct);
        var current = await WithEffectiveAttention(db, db.InboxMessages.Where(m => m.MailboxAlias == alias
            && m.ProviderMessageId == messageId && m.ContentVersion == contentVersion && m.HandledAtUtc == null))
            .SingleOrDefaultAsync(ct);
        if (grant is null || current is null || !InboxMessageView.NeedsAttention(current.Category))
        {
            return null;
        }
        var message = current.Message;

        // PostgreSQL timestamps have microsecond precision; undo compares the exact stored stamp.
        var now = time.GetUtcNow();
        var at = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var undo = new InboxAttentionUndo(alias, messageId, contentVersion, grant.Value, disposition, at,
            message.Attention, message.ClassifiedAtUtc);
        SetDisposition(message, disposition, at);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return undo;
    }

    public async Task<bool> UndoDismissalAsync(Guid ownerId, InboxAttentionUndo undo, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var message = db.InboxMessages.Where(m => m.MailboxAlias == undo.Alias && m.ProviderMessageId == undo.MessageId
            && m.ContentVersion == undo.ContentVersion && db.ConnectedAccounts.Any(a => a.ConnectionId == undo.Alias
                && a.Revision == undo.GrantRevision && (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0));
        return undo.Disposition switch
        {
            InboxDisposition.Handled => await message.Where(m => m.HandledAtUtc == undo.ChangedAt)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.HandledAtUtc, (DateTimeOffset?)null), ct) == 1,
            InboxDisposition.NotForMe => await message.Where(m => m.HandledAtUtc == null && m.Attention == MailCategory.NotForMe
                    && m.ClassifiedAtUtc == undo.ChangedAt)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Attention, undo.Attention)
                    .SetProperty(m => m.ClassifiedAtUtc, undo.ClassifiedAt), ct) == 1,
            _ => throw new ArgumentOutOfRangeException(nameof(undo))
        };
    }

    internal static void SetDisposition(InboxMessageRecord message, InboxDisposition disposition, DateTimeOffset at)
    {
        switch (disposition)
        {
            case InboxDisposition.Handled:
                message.HandledAtUtc = at;
                break;
            case InboxDisposition.NotForMe:
                message.Attention = MailCategory.NotForMe;
                message.ClassifiedAtUtc = at;
                break;
            case InboxDisposition.NeedsMe:
                message.Attention = MailCategory.NeedsMe;
                message.ClassifiedAtUtc = at;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(disposition));
        }
    }

    /// <summary>
    /// Returns unhandled messages, unclassified first. Each ID binds the mailbox and content version, so a
    /// classification is saved only for the content that was read.
    /// </summary>
    public async Task<IReadOnlyList<MailContent>> ReadMessagesAsync(Guid ownerId, string? connectionAlias, int maxMessages,
        CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, cancellationToken);
        var messages = await db.InboxMessages.AsNoTracking()
            .Where(m => m.HandledAtUtc == null && (connectionAlias == null || m.MailboxAlias == connectionAlias))
            .OrderBy(m => m.ClassifiedAtUtc != null).ThenByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId)
            .Take(maxMessages)
            .Select(m => new { m.MailboxAlias, m.ContentVersion, m.ProviderMessageId, m.Sender, m.Subject, m.Preview })
            .ToListAsync(cancellationToken);
        return messages.Select(m => new MailContent(ContentId(m.MailboxAlias, m.ContentVersion, m.ProviderMessageId),
            m.Sender, m.Subject, ReadPreview(cache, ownerId, m.MailboxAlias, m.ProviderMessageId, m.Preview))).ToList();
    }

    public async Task<MailContent?> ReadMessageAsync(Guid ownerId, string connectionAlias, string messageId,
        CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, cancellationToken);
        var message = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == connectionAlias && m.ProviderMessageId == messageId)
            .Select(m => new { m.MailboxAlias, m.ContentVersion, m.ProviderMessageId, m.Sender, m.Subject, m.Preview })
            .SingleOrDefaultAsync(cancellationToken);
        return message is null ? null : new MailContent(ContentId(message.MailboxAlias, message.ContentVersion, message.ProviderMessageId),
            message.Sender, message.Subject, ReadPreview(cache, ownerId, message.MailboxAlias, message.ProviderMessageId, message.Preview));
    }

    /// <summary>Binds a classification to the mailbox, message and content version that were read.</summary>
    internal static string ContentId(string alias, int contentVersion, string messageId) => $"{alias}:{contentVersion}:{messageId}";

    /// <summary>
    /// Reads the latest <paramref name="maxMessages"/> synced messages in the selected message's thread on that connection,
    /// oldest first, or null when the owner has no such message. A message without a thread id is its own thread.
    /// </summary>
    public async Task<IReadOnlyList<MailContent>?> ReadThreadAsync(Guid ownerId, string connectionAlias, string messageId,
        int maxMessages, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, cancellationToken);
        var selected = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == connectionAlias && m.ProviderMessageId == messageId)
            .Select(m => new { m.ConversationId })
            .SingleOrDefaultAsync(cancellationToken);
        if (selected is null)
        {
            return null;
        }

        var conversationId = selected.ConversationId;
        var messages = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == connectionAlias && (conversationId == null
                ? m.ProviderMessageId == messageId : m.ConversationId == conversationId))
            .OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId)
            .Take(Math.Max(1, maxMessages))
            .Select(m => new { m.MailboxAlias, m.ContentVersion, m.ProviderMessageId, m.Sender, m.Subject, m.Preview })
            .ToListAsync(cancellationToken);
        messages.Reverse();
        return messages.Select(m => new MailContent(ContentId(m.MailboxAlias, m.ContentVersion, m.ProviderMessageId),
            m.Sender, m.Subject, ReadPreview(cache, ownerId, m.MailboxAlias, m.ProviderMessageId, m.Preview))).ToList();
    }

    public async Task<IReadOnlyList<InboxThreadConnection>> ListThreadConnectionsAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.MailboxAccounts.AsNoTracking()
            .OrderBy(a => a.Alias)
            .Select(a => new InboxThreadConnection(a.Alias,
                db.ConnectedAccounts.Where(c => c.ConnectionId == a.Alias).Select(c => c.Provider).FirstOrDefault() ?? a.Provider,
                db.ConnectedAccounts.Any(c => c.ConnectionId == a.Alias),
                db.InboxSyncStates.Any(s => s.MailboxAlias == a.Alias && s.Status == InboxSyncStatus.Reconnect),
                a.DisplayName,
                db.InboxSyncStates.Where(s => s.MailboxAlias == a.Alias).Select(s => s.LastSuccessAtUtc).FirstOrDefault()))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<InboxThreadMessage>> ListThreadMessagesAsync(Guid ownerId, string? connectionAlias,
        DateTimeOffset? activeSince, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var messages = db.InboxMessages.AsNoTracking()
            .Where(m => connectionAlias == null || m.MailboxAlias == connectionAlias);
        if (activeSince is { } since)
        {
            // Keeps every synced message of a thread that had activity in the window, so the thread is complete.
            messages = messages.Where(m => (m.ConversationId == null && m.ReceivedAtUtc >= since)
                || (m.ConversationId != null && db.InboxMessages.Any(o => o.MailboxAlias == m.MailboxAlias
                    && o.ConversationId == m.ConversationId && o.ReceivedAtUtc >= since)));
        }
        return await WithEffectiveAttention(db, messages)
            .Select(row => new InboxThreadMessage(row.Message.MailboxAlias, row.Message.ConversationId, row.Message.ProviderMessageId,
                row.Message.Sender, row.Message.Subject, row.Message.ReceivedAtUtc, row.Message.HandledAtUtc == null
                    && row.Category != null && row.Category != MailCategory.None && row.Category != MailCategory.NotForMe))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<InboxThreadPreview>> ReadPreviewsAsync(Guid ownerId,
        IReadOnlyCollection<(string MailboxAlias, string MessageId)> messages, CancellationToken ct)
    {
        if (messages.Count == 0)
        {
            return [];
        }

        var wanted = messages.ToHashSet();
        var ids = wanted.Select(m => m.MessageId).Distinct(StringComparer.Ordinal).ToList();
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var stored = await db.InboxMessages.AsNoTracking()
            .Where(m => ids.Contains(m.ProviderMessageId))
            .Select(m => new { m.MailboxAlias, m.ProviderMessageId, m.Preview })
            .ToListAsync(ct);
        // The query matches on message id only; the same id on another of the owner's mailboxes is dropped here.
        return stored.Where(m => wanted.Contains((m.MailboxAlias, m.ProviderMessageId)))
            .Select(m => new InboxThreadPreview(m.MailboxAlias, m.ProviderMessageId,
                ReadPreview(cache, ownerId, m.MailboxAlias, m.ProviderMessageId, m.Preview)))
            .ToList();
    }

    /// <summary>
    /// Parses a <see cref="ContentId"/>. A malformed ID, or one for a mailbox other than <paramref name="connectionAlias"/>
    /// (when set), is rejected so a classification can't reach other content.
    /// </summary>
    internal static bool TryParseContentId(string value, string? connectionAlias, out string alias, out int contentVersion, out string messageId)
    {
        var parts = value.Split(':', 3);
        (alias, contentVersion, messageId) = ("", 0, "");
        if (parts.Length != 3 || !int.TryParse(parts[1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out contentVersion)
            || (connectionAlias is not null && parts[0] != connectionAlias))
        {
            contentVersion = 0;
            return false;
        }
        (alias, messageId) = (parts[0], parts[2]);
        return true;
    }

    /// <summary>Unreadable previews read as empty; the next full Inbox refresh replaces them and bumps the content version.</summary>
    internal static string ReadPreview(ProtectedCache cache, Guid ownerId, string alias, string messageId, string? stored) =>
        stored is not null && ProtectedCache.TryUnprotect(cache.ForMailbox(ownerId, alias, "preview", messageId), stored, out var preview)
            ? preview!
            : "";

    internal const string UnreadableRationale = "Explanation unavailable.";
    internal const int MaxRationaleLength = 300;

    // The model's text may end in half a surrogate pair, which PostgreSQL rejects.
    internal static string CleanRationale(string reason) => InboxText.Clean(reason, MaxRationaleLength);

    public async Task SaveAsync(Guid ownerId, string? connectionAlias, IReadOnlyList<MailClassification> classifications,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await contexts.CreateDbContextAsync(ownerId, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        foreach (var classification in classifications)
        {
            if (!TryParseContentId(classification.MessageId, connectionAlias, out var alias, out var version, out var id))
            {
                continue;
            }

            var rationale = cache.ForMailbox(ownerId, alias, "rationale", id).Protect(CleanRationale(classification.Reason));
            await db.InboxMessages
                .Where(m => m.MailboxAlias == alias && m.ProviderMessageId == id && m.ContentVersion == version
                    && m.Attention != MailCategory.NotForMe && m.Attention != MailCategory.NeedsMe)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Attention, classification.Category)
                    .SetProperty(m => m.Suggestion, classification.Suggestion)
                    .SetProperty(m => m.ClassificationRationale, rationale)
                    .SetProperty(m => m.ClassifiedAtUtc, now), cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Applies a provider copy to a saved message and returns whether it counts as an update. Changed sender, subject or
    /// preview bumps the content version and clears the classification, which described the old content. An unreadable
    /// saved preview can't prove the content is unchanged, so it is replaced and reclassified.
    /// </summary>
    internal static bool Merge(InboxMessageRecord record, InboxMessage message, IDataProtector preview, DateTimeOffset now,
        bool preserveDisposition = false)
    {
        string? previousPreview = null;
        var previewChanged = record.Preview is null
            ? message.Preview is not null
            : !ProtectedCache.TryUnprotect(preview, record.Preview, out previousPreview) || previousPreview != message.Preview;
        var updated = true;
        if (record.Sender != message.Sender || record.Subject != message.Subject || previewChanged)
        {
            record.ContentVersion++;
            if (!preserveDisposition || record.Attention is not (MailCategory.NeedsMe or MailCategory.NotForMe))
            {
                record.Attention = null;
                record.ClassifiedAtUtc = null;
            }
            record.Suggestion = null;
            record.ClassificationRationale = null;
        }
        else
        {
            updated = record.IsRead != message.IsRead || record.ReceivedAtUtc != message.ReceivedAt
                || record.ConversationId != message.ConversationId;
        }
        if (previewChanged)
        {
            record.Preview = message.Preview is null ? null : preview.Protect(message.Preview);
        }
        Copy(message, record, now);
        return updated;
    }

    internal static InboxMessageRecord Create(Guid ownerId, string alias, InboxMessage message, IDataProtector preview, DateTimeOffset now)
    {
        var created = new InboxMessageRecord
        {
            OwnerId = ownerId, MailboxAlias = alias, ProviderMessageId = message.Id, FirstSeenAtUtc = now,
            Preview = message.Preview is null ? null : preview.Protect(message.Preview)
        };
        Copy(message, created, now);
        return created;
    }

    private static void Copy(InboxMessage message, InboxMessageRecord record, DateTimeOffset now)
    {
        record.Sender = message.Sender;
        record.SenderKey = CleanupGrouping.SenderKey(message.Sender);
        record.Subject = message.Subject;
        record.ReceivedAtUtc = message.ReceivedAt;
        record.IsRead = message.IsRead;
        record.ConversationId = message.ConversationId;
        record.UpdatedAtUtc = now;
    }

    private static async Task<InboxSyncState> GetOrAddStateAsync(TayOsDbContext db, Guid ownerId, string alias, CancellationToken ct)
    {
        var state = await db.InboxSyncStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);
        if (state is null)
        {
            state = new InboxSyncState { OwnerId = ownerId, MailboxAlias = alias, Status = InboxSyncStatus.NeverSynced };
            db.InboxSyncStates.Add(state);
        }
        return state;
    }
}
