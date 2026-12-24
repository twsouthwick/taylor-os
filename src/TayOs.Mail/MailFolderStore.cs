using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Mail;

/// <summary>A watched folder's saved cursor, or null when the next sync takes a snapshot, for one watch of the folder.</summary>
internal sealed record WatchedFolderCursor(string FolderId, Guid WatchId, string? Cursor);

/// <summary>Changes read from one folder in one sync, applied atomically.</summary>
internal sealed record MailFolderSyncBatch(
    IReadOnlyCollection<MailFolderMessage> Upserts, IReadOnlyCollection<string> Removed, bool IsFullSnapshot, string Cursor,
    bool CursorReset)
{
    public IReadOnlySet<string> RemovedFromAllFolders { get; init; } = new HashSet<string>();
}

/// <param name="Unwatched">The folder was unwatched before the changes were saved, so nothing was saved.</param>
/// <param name="Moved">Rows removed from other watched folders because the message left them.</param>
internal sealed record MailFolderApplyResult(InboxWriteResult Result, bool Unwatched = false, int Added = 0, int Updated = 0,
    int Removed = 0, int Moved = 0);

/// <summary>
/// The owner's watched folders and their local message copies. Sync writes are fenced like Inbox writes, on the grant and
/// the job's lease, and on the folder still being watched. Nothing here writes to the provider.
/// </summary>
internal sealed partial class MailFolderStore(IUserDbContextFactory contexts, TimeProvider time, ProtectedCache cache, MailPlatform platform,
    IOwnerChangePublisher ownerChanges, ICurrentUser currentUser, IDatabaseTextQueries textQueries)
{
    internal const string PreviewField = "folder-preview";
    private const string CursorField = "folder-cursor";

    public async Task<IReadOnlyList<WatchedMailFolder>> GetWatchedAsync(string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.WatchedMailFolders.AsNoTracking().Where(f => f.MailboxAlias == alias)
            .OrderBy(f => f.DisplayName).ThenBy(f => f.FolderId)
            .Select(f => new WatchedMailFolder(f.FolderId, f.DisplayName, f.Status, f.LastSuccessAtUtc, f.LastError))
            .ToListAsync(ct);
    }

    /// <summary>The watched folders' cursors. A cursor that can't be decrypted reads as null, so the folder takes a snapshot.</summary>
    public async Task<IReadOnlyList<WatchedFolderCursor>> GetCursorsAsync(string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        var rows = await db.WatchedMailFolders.AsNoTracking().Where(f => f.MailboxAlias == alias)
            .OrderBy(f => f.WatchedAtUtc).ThenBy(f => f.FolderId)
            .Select(f => new { f.FolderId, f.WatchId, f.Cursor }).ToListAsync(ct);
        return [.. rows.Select(r => new WatchedFolderCursor(r.FolderId, r.WatchId,
            r.Cursor is not null && ProtectedCache.TryUnprotect(CursorProtector(ownerId, alias, r.FolderId), r.Cursor, out var cursor)
                ? cursor : null))];
    }

    /// <summary>Watches a folder. Returns false when the account isn't connected with mail read access.</summary>
    public async Task<bool> WatchAsync(string alias, MailFolder folder, CancellationToken ct)
    {
        await using var locked = await OwnerLockedDb.OpenAsync(contexts, ct);
        var db = locked.Db;
        if (!await platform.Mailboxes(db).AnyAsync(a => a.Alias == alias, ct))
        {
            return false;
        }
        var row = await db.WatchedMailFolders.SingleOrDefaultAsync(f => f.MailboxAlias == alias && f.FolderId == folder.Id, ct);
        if (row is null)
        {
            db.WatchedMailFolders.Add(row = new WatchedMailFolderRecord
            {
                MailboxAlias = alias, FolderId = folder.Id, WatchedAtUtc = time.GetUtcNow(), WatchId = Guid.NewGuid(),
                Status = InboxSyncStatus.NeverSynced
            });
        }
        row.DisplayName = InboxText.Clean(folder.DisplayName, 256);
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        ownerChanges.Publish(db.RequiredOwnerId, MailChangeTopics.Folders(alias));
        return true;
    }

    /// <summary>
    /// Stops syncing a folder and removes its saved messages and cursor. A sync that read the folder before this commits
    /// finds it unwatched and saves nothing.
    /// </summary>
    public async Task<bool> UnwatchAsync(string alias, string folderId, CancellationToken ct)
    {
        await using var locked = await OwnerLockedDb.OpenAsync(contexts, ct);
        var db = locked.Db;
        var ids = await db.InboxMessagesWithHandoffs.Where(m => m.MailboxAlias == alias && m.FolderId == folderId)
            .Select(m => m.ProviderMessageId).ToArrayAsync(ct);
        // The messages cascade with the folder row.
        var removed = await db.WatchedMailFolders.Where(f => f.MailboxAlias == alias && f.FolderId == folderId).ExecuteDeleteAsync(ct);
        if (removed > 0)
        {
            await WatchedMailIndex.RefreshAsync(db, cache, alias, time.GetUtcNow(), ids, new HashSet<string>(), ct);
            await MessageBodyStore.PurgeOrphansAsync(db, alias, ct);
        }
        await locked.CommitAsync(ct);
        if (removed > 0)
        {
            ownerChanges.Publish(db.RequiredOwnerId, MailChangeTopics.Folders(alias));
            ownerChanges.Publish(db.RequiredOwnerId, MailChangeTopics.Inbox(alias));
        }
        return removed > 0;
    }

    /// <summary>
    /// Applies one folder's complete sync in a single transaction. Each upserted message leaves the other watched folders it
    /// is no longer in, so a message moved between watched folders isn't kept twice. Nothing is written unless
    /// <paramref name="fence"/> holds and the folder is still watched by <paramref name="watchId"/>, the watch whose cursor the
    /// sync read from.
    /// </summary>
    public async Task<MailFolderApplyResult> ApplyAsync(string alias, string folderId, Guid watchId, MailFolderSyncBatch batch,
        InboxWriteFence fence, CancellationToken ct)
    {
        if (!InboxStore.IsOwnedBy(fence, currentUser.User.Id))
        {
            return new MailFolderApplyResult(InboxWriteResult.LeaseLost);
        }

        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await InboxStore.CheckFenceAsync(db, platform, alias, fence, ct);
        if (fenced != InboxWriteResult.Saved)
        {
            return new MailFolderApplyResult(fenced);
        }
        var folder = await db.WatchedMailFolders.SingleOrDefaultAsync(f => f.MailboxAlias == alias && f.FolderId == folderId
            && f.WatchId == watchId, ct);
        if (folder is null)
        {
            return new MailFolderApplyResult(InboxWriteResult.Saved, Unwatched: true);
        }

        var now = time.GetUtcNow();
        await WatchedMailIndex.RemoveExcludedAsync(db, cache, alias, batch.RemovedFromAllFolders, ct);
        var upsertIds = batch.Upserts.Select(u => u.Message.Id).ToHashSet(StringComparer.Ordinal);
        var removedIds = batch.Removed.ToHashSet(StringComparer.Ordinal);
        var messages = db.MailFolderMessages.Where(m => m.MailboxAlias == alias && m.FolderId == folderId);
        if (!batch.IsFullSnapshot)
        {
            messages = messages.Where(m => upsertIds.Contains(m.ProviderMessageId) || removedIds.Contains(m.ProviderMessageId));
        }
        var existing = await messages.ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);
        int added = 0, updated = 0, removed = 0, moved = 0;
        foreach (var upsert in batch.Upserts)
        {
            var message = upsert.Message;
            var preview = cache.ForMailbox(ownerId, alias, PreviewField, message.Id);
            if (existing.TryGetValue(message.Id, out var row))
            {
                if (Merge(row, message, preview, now)) updated++;
            }
            else
            {
                row = new MailFolderMessageRecord
                {
                    OwnerId = ownerId, MailboxAlias = alias, FolderId = folderId, ProviderMessageId = message.Id, FirstSeenAtUtc = now
                };
                Merge(row, message, preview, now);
                existing.Add(message.Id, row);
                db.MailFolderMessages.Add(row);
                added++;
            }
        }

        var affected = new HashSet<string>(upsertIds, StringComparer.Ordinal);
        if (upsertIds.Count > 0)
        {
            var folders = batch.Upserts.GroupBy(u => u.Message.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last().FolderIds.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            var elsewhere = await db.MailFolderMessages
                .Where(m => m.MailboxAlias == alias && m.FolderId != folderId && upsertIds.Contains(m.ProviderMessageId))
                .ToListAsync(ct);
            foreach (var other in elsewhere.Where(o => !folders[o.ProviderMessageId].Contains(o.FolderId)))
            {
                db.MailFolderMessages.Remove(other);
                moved++;
            }
        }

        foreach (var (id, row) in existing)
        {
            if (db.Entry(row).State != EntityState.Added && (removedIds.Contains(id) || (batch.IsFullSnapshot && !upsertIds.Contains(id))))
            {
                db.MailFolderMessages.Remove(row);
                affected.Add(id);
                removed++;
            }
        }

        folder.Cursor = CursorProtector(ownerId, alias, folderId).Protect(batch.Cursor);
        folder.Status = InboxSyncStatus.Succeeded;
        folder.LastAttemptAtUtc = now;
        folder.LastSuccessAtUtc = now;
        folder.LastError = null;
        if (batch.CursorReset)
        {
            folder.CursorResets++;
        }

        await db.SaveChangesAsync(ct);
        // Accounts that already watched folders can have saved memberships even when this delta is empty.
        var index = db.InboxMessages;
        var unindexed = await db.MailFolderMessages.Where(m => m.MailboxAlias == alias && m.FolderId == folderId
                && !index.Any(i => i.MailboxAlias == alias && i.ProviderMessageId == m.ProviderMessageId))
            .Select(m => m.ProviderMessageId).ToListAsync(ct);
        affected.UnionWith(unindexed);
        var movedFromInbox = batch.Upserts.Where(m => !m.FolderIds.Contains("INBOX", StringComparer.Ordinal))
            .Select(m => m.Message.Id).ToHashSet(StringComparer.Ordinal);
        await WatchedMailIndex.RefreshAsync(db, cache, alias, now, affected, movedFromInbox, ct, deferUnmatched: true);
        await MessageBodyStore.PurgeOrphansAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
        ownerChanges.Publish(ownerId, MailChangeTopics.Folders(alias));
        if (affected.Count > 0 || batch.RemovedFromAllFolders.Count > 0)
            ownerChanges.Publish(ownerId, MailChangeTopics.Inbox(alias));
        return new MailFolderApplyResult(InboxWriteResult.Saved, false, added, updated, removed, moved);
    }

    /// <summary>Discards hidden rows only after the mailbox's folders had a chance to claim their handoffs.</summary>
    public async Task<InboxWriteResult> CompleteHandoffsAsync(string alias, InboxWriteFence fence, CancellationToken ct)
    {
        if (!InboxStore.IsOwnedBy(fence, currentUser.User.Id)) return InboxWriteResult.LeaseLost;
        await using var db = await contexts.CreateDbContextAsync(ct);
        var pending = db.InboxMessagesWithHandoffs.Where(m => m.MailboxAlias == alias && m.PendingFolderHandoff);
        if (!await pending.AnyAsync(ct)) return InboxWriteResult.Saved;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await InboxStore.CheckFenceAsync(db, platform, alias, fence, ct);
        if (fenced != InboxWriteResult.Saved) return fenced;
        var ids = await pending.Select(m => m.ProviderMessageId).ToArrayAsync(ct);
        // A message that left the Inbox and every watched folder can still be in Sent.
        await WatchedMailIndex.RemoveExcludedAsync(db, cache, alias, ids, ct, includeSent: false);
        await MessageBodyStore.PurgeOrphansAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
        return InboxWriteResult.Saved;
    }

    /// <summary>
    /// Records a failed folder sync. Its messages and cursor stay as they were. A failure from a superseded grant or attempt,
    /// or for a folder no longer watched by <paramref name="watchId"/>, is discarded.
    /// </summary>
    public async Task<bool> RecordFailureAsync(string alias, string folderId, Guid watchId, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct)
    {
        if (!InboxStore.IsOwnedBy(fence, currentUser.User.Id))
        {
            return false;
        }

        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fenced = await InboxStore.CheckFenceAsync(db, platform, alias, fence, ct);
        if (!InboxStore.CanRecordFailure(fenced, onlyIfCancelRequested: false))
        {
            return false;
        }
        var folder = await db.WatchedMailFolders.SingleOrDefaultAsync(f => f.MailboxAlias == alias && f.FolderId == folderId
            && f.WatchId == watchId, ct);
        if (folder is null)
        {
            return false;
        }
        folder.Status = status;
        folder.LastAttemptAtUtc = time.GetUtcNow();
        folder.LastError = error.Length > 256 ? error[..256] : error;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        ownerChanges.Publish(ownerId, MailChangeTopics.Folders(alias));
        return true;
    }

    private IDataProtector CursorProtector(Guid ownerId, string alias, string folderId) =>
        cache.ForMailbox(ownerId, alias, CursorField, folderId);

    // Copies a provider message onto a saved row and returns whether anything shown changed.
    private static bool Merge(MailFolderMessageRecord row, InboxMessage message, IDataProtector preview, DateTimeOffset now)
    {
        string? previous = null;
        var previewChanged = row.Preview is null
            ? message.Preview is not null
            : !ProtectedCache.TryUnprotect(preview, row.Preview, out previous) || previous != message.Preview;
        var changed = previewChanged || row.Sender != message.Sender || row.Subject != message.Subject || row.IsRead != message.IsRead
            || row.ReceivedAtUtc != message.ReceivedAt || row.ConversationId != message.ConversationId;
        if (previewChanged)
        {
            row.Preview = message.Preview is null ? null : preview.Protect(message.Preview);
        }
        row.Sender = message.Sender;
        row.SenderKey = CleanupGrouping.SenderKey(message.Sender);
        row.Subject = message.Subject;
        row.ReceivedAtUtc = message.ReceivedAt;
        row.IsRead = message.IsRead;
        row.ConversationId = message.ConversationId;
        row.UpdatedAtUtc = now;
        return changed;
    }
}
