using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Mail;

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
    public IReadOnlySet<string> RemovedFromAllFolders { get; init; } = new HashSet<string>();
}

internal interface IInboxStore
{
    Task<InboxOverview> GetOverviewAsync(InboxQuery query, CancellationToken ct);
    Task<bool> SetHandledAsync(string alias, string messageId, bool handled, CancellationToken ct);
    Task<string?> GetCursorAsync(string alias, CancellationToken ct);
    Task<InboxApplyResult> ApplyAsync(string alias, InboxSyncBatch batch, InboxWriteFence fence, CancellationToken ct);
    Task<bool> RecordFailureAsync(string alias, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct, bool onlyIfCancelRequested = false);
}

/// <summary>
/// The owner's local Inbox copy. It also feeds Copilot classification (<see cref="IMailContentSource"/>) and
/// stores its results (<see cref="IMailClassificationStore"/>); neither reaches the provider.
/// Sync, failure, disposition and classification writes live here; reads are in InboxStore.Queries.cs.
/// </summary>
internal sealed partial class InboxStore(IUserDbContextFactory contexts, TimeProvider time, ProtectedCache cache, MailPlatform platform,
    IOwnerChangePublisher ownerChanges, ICurrentUser currentUser, IDatabaseTextQueries textQueries)
    : IInboxStore, IMailInbox, IMailContentSource, IMailClassificationStore, IInboxThreadIndex
{
    /// <summary>
    /// Returns the saved cursor, or null when there is none or it can't be decrypted. Null makes the sync take a full
    /// snapshot, which replaces the cursor and previews only if <see cref="ApplyAsync"/> passes its write checks.
    /// </summary>
    public async Task<string?> GetCursorAsync(string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        var stored = await db.InboxSyncStates.Where(s => s.MailboxAlias == alias).Select(s => s.Cursor).SingleOrDefaultAsync(ct);
        return stored is not null && ProtectedCache.TryUnprotect(cache.ForMailbox(ownerId, alias, "cursor"), stored, out var cursor)
            ? cursor
            : null;
    }

    /// <summary>
    /// Applies one complete sync in a single transaction, so a failed read never leaves a partial snapshot.
    /// Nothing is written unless <paramref name="fence"/> still holds.
    /// </summary>
    public async Task<InboxApplyResult> ApplyAsync(string alias, InboxSyncBatch batch, InboxWriteFence fence, CancellationToken ct)
    {
        if (!IsOwnedBy(fence, currentUser.User.Id))
        {
            return new InboxApplyResult(InboxWriteResult.LeaseLost);
        }

        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await CheckFenceAsync(db, alias, fence, ct);
        if (fenced != InboxWriteResult.Saved)
        {
            return new InboxApplyResult(fenced);
        }

        var now = time.GetUtcNow();
        var state = await GetOrAddStateAsync(db, alias, ct);
        await WatchedMailIndex.RemoveExcludedAsync(db, cache, alias, batch.RemovedFromAllFolders, ct);
        var upsertIds = batch.Upserts.Select(m => m.Id).ToArray();
        var removedIds = batch.Removed;
        var messages = db.InboxMessagesWithHandoffs.Where(m => m.MailboxAlias == alias);
        var existing = await (batch.IsFullSnapshot
                ? messages.Where(m => (m.FolderId == null && !m.PendingFolderHandoff) || upsertIds.Contains(m.ProviderMessageId))
                : messages.Where(m => (m.FolderId == null && !m.PendingFolderHandoff && removedIds.Contains(m.ProviderMessageId))
                    || upsertIds.Contains(m.ProviderMessageId)))
            .ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);
        var triage = await db.InboxTriageStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias
            && s.GrantRevision == fence.GrantRevision, ct);

        var changes = InboxMessageMerge.Reconcile(ownerId, alias, existing, batch,
            id => cache.ForMailbox(ownerId, alias, "preview", id), now, triageReported: triage?.ReportId is not null);
        db.InboxMessages.AddRange(changes.Added);
        var memberships = await WatchedMailIndex.ReadAsync(db, alias, changes.Removed.Select(m => m.ProviderMessageId).ToArray(), ct);
        var deferUnmatched = changes.Removed.Count > 0 && await db.WatchedMailFolders.AnyAsync(f => f.MailboxAlias == alias, ct);
        var changedThreads = changes.ChangedThreads.ToHashSet(StringComparer.Ordinal);
        List<InboxMessageRecord> removed = [];
        foreach (var row in changes.Removed)
        {
            if (WatchedMailIndex.Choose(memberships[row.ProviderMessageId], null) is { } membership)
            {
                WatchedMailIndex.Merge(row, cache, membership, now, preserveDisposition: triage?.ReportId is not null && row.Triage is not null);
                changedThreads.Add(InboxTriageStore.ThreadKey(row));
            }
            else if (deferUnmatched)
            {
                row.PendingFolderHandoff = true;
            }
            else
            {
                removed.Add(row);
            }
        }
        db.InboxMessages.RemoveRange(removed);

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
            if (batch.TriageConsentId is { } consent && triage.ConsentId == consent
                && triage.ConsentVersion == InboxTriageState.CurrentConsentVersion && (triage.SyncId is not null || batch.IsFullSnapshot))
            {
                // An empty Inbox delta can still hide a changed sent or archived message in one of its conversations.
                triage.SyncId = Guid.NewGuid();
            }
            await InboxTriageStore.InvalidateAsync(db, cache, triage, changedThreads, removed, ct);
        }

        await db.SaveChangesAsync(ct);
        await MessageBodyStore.PurgeOrphansAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
        ownerChanges.Publish(ownerId, MailChangeTopics.Inbox(alias));
        if (batch.RemovedFromAllFolders.Count > 0) ownerChanges.Publish(ownerId, MailChangeTopics.Folders(alias));
        return new InboxApplyResult(InboxWriteResult.Saved, changes.Added.Count, changes.Updated, changes.Removed.Count);
    }

    /// <summary>
    /// Records a failed or cancelled refresh. Messages and the cursor stay as they were. A failure from a
    /// superseded grant or an attempt that lost its lease is discarded, so it can't hide a newer state.
    /// With <paramref name="onlyIfCancelRequested"/>, it records only when the owner cancelled this attempt.
    /// </summary>
    public async Task<bool> RecordFailureAsync(string alias, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct, bool onlyIfCancelRequested = false)
    {
        if (!IsOwnedBy(fence, currentUser.User.Id))
        {
            return false;
        }

        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await CheckFenceAsync(db, alias, fence, ct);
        if (!CanRecordFailure(fenced, onlyIfCancelRequested))
        {
            return false;
        }

        var state = await GetOrAddStateAsync(db, alias, ct);
        state.Status = status;
        state.LastAttemptAtUtc = time.GetUtcNow();
        state.LastError = error.Length > 256 ? error[..256] : error;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        ownerChanges.Publish(ownerId, MailChangeTopics.Inbox(alias));
        return true;
    }

    // Takes the owner lock that reconnect also takes, then this attempt's job lease, so neither can change
    // until the write commits.
    private Task<InboxWriteResult> CheckFenceAsync(TayOsDbContextBase db, string alias, InboxWriteFence fence, CancellationToken ct) =>
        CheckFenceAsync(db, platform, alias, fence, ct);

    internal static async Task<InboxWriteResult> CheckFenceAsync(TayOsDbContextBase db, MailPlatform platform, string alias,
        InboxWriteFence fence, CancellationToken ct)
    {
        await db.LockUserAsync(ct);
        var current = fence.GrantRevision is { } revision
            ? await platform.Accounts(db).AnyAsync(a => a.Alias == alias && a.Revision == revision, ct)
            : await db.AccountConnections.AnyAsync(a => a.Alias == alias, ct);
        return FenceResult(current, current ? await platform.LockAsync(fence.Lease, db, ct) : JobLeaseState.Lost);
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
    public async Task<bool> SetHandledAsync(string alias, string messageId, bool handled, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        DateTimeOffset? value = handled ? time.GetUtcNow() : null;
        return await InboxQueries.ReadableMessages(db, platform).Where(m => m.MailboxAlias == alias && m.ProviderMessageId == messageId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.HandledAtUtc, value), ct) == 1;
    }

    public async Task<InboxAttentionUndo?> DismissAsync(string alias, string messageId, int contentVersion,
        InboxDisposition disposition, CancellationToken ct)
    {
        if (disposition is not (InboxDisposition.Handled or InboxDisposition.NotForMe))
        {
            throw new ArgumentOutOfRangeException(nameof(disposition));
        }

        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var grant = await platform.Mailboxes(db).Where(a => a.Alias == alias).Select(a => (Guid?)a.Revision).SingleOrDefaultAsync(ct);
        var current = await InboxQueries.WithEffectiveAttention(db, platform, db.InboxMessages.Where(m => m.MailboxAlias == alias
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

    public async Task<bool> UndoDismissalAsync(InboxAttentionUndo undo, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var mailboxes = platform.Mailboxes(db);
        var message = db.InboxMessages.Where(m => m.MailboxAlias == undo.Alias && m.ProviderMessageId == undo.MessageId
            && m.ContentVersion == undo.ContentVersion && mailboxes.Any(a => a.Alias == undo.Alias && a.Revision == undo.GrantRevision));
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

    internal const string UnreadableRationale = "Explanation unavailable.";
    internal const int MaxRationaleLength = 300;

    // The model's text may end in half a surrogate pair, which PostgreSQL rejects.
    internal static string CleanRationale(string reason) => InboxText.Clean(reason, MaxRationaleLength);

    public async Task SaveAsync(string? connectionAlias, IReadOnlyList<MailClassification> classifications,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var ownerId = db.RequiredOwnerId;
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

    private static async Task<InboxSyncState> GetOrAddStateAsync(TayOsDbContextBase db, string alias, CancellationToken ct)
    {
        var state = await db.InboxSyncStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);
        if (state is null)
        {
            state = new InboxSyncState { MailboxAlias = alias, Status = InboxSyncStatus.NeverSynced };
            db.InboxSyncStates.Add(state);
        }
        return state;
    }
}

internal static class InboxStoreRegistration
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Registers the owner's local Inbox copy. It feeds AI classification and summaries and saves their results, and
        /// serves the source-neutral thread reads the Messages pane uses; none of them reach the provider.
        /// </summary>
        internal ITayOsBuilder AddInboxStore()
        {
            var services = builder.Builder.Services;
            services.TryAddScoped<InboxStore>();
            services.TryAddScoped<IInboxStore>(provider => provider.GetRequiredService<InboxStore>());
            services.TryAddScoped<IMailInbox>(provider => provider.GetRequiredService<InboxStore>());
            services.TryAddScoped<IMailContentSource>(provider => provider.GetRequiredService<InboxStore>());
            services.TryAddScoped<IMailClassificationStore>(provider => provider.GetRequiredService<InboxStore>());
            services.TryAddScoped<IInboxThreadIndex>(provider => provider.GetRequiredService<InboxStore>());
            services.TryAddScoped<IMessageThreadSource, InboxMessageThreadSource>();
            return builder;
        }
    }
}
