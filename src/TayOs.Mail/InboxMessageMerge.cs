using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Mail;

/// <summary>The saved rows a sync batch adds or removes, and the conversations whose content changed.</summary>
internal sealed record InboxBatchChanges(
    IReadOnlyList<InboxMessageRecord> Added, IReadOnlyList<InboxMessageRecord> Removed, int Updated,
    IReadOnlySet<string> ChangedThreads);

/// <summary>
/// Maps provider messages onto saved Inbox rows and decides what a sync batch changes. It has no database access, so
/// <see cref="InboxStore.ApplyAsync"/> owns the transaction, fence and persistence of the result.
/// </summary>
internal static class InboxMessageMerge
{
    /// <summary>
    /// Merges <paramref name="batch"/> into <paramref name="existing"/>, keyed by provider message id. Updates are applied
    /// to the tracked rows in place; new rows are added to <paramref name="existing"/> and returned in
    /// <see cref="InboxBatchChanges.Added"/>. A full snapshot removes every saved message it doesn't list; a delta
    /// removes only the messages it names. With <paramref name="triageReported"/>, a triaged message keeps the owner's
    /// Needs me or Not for me choice when its content changes.
    /// </summary>
    internal static InboxBatchChanges Reconcile(Guid ownerId, string alias, IDictionary<string, InboxMessageRecord> existing,
        InboxSyncBatch batch, Func<string, IDataProtector> preview, DateTimeOffset now, bool triageReported)
    {
        var changedThreads = new HashSet<string>(StringComparer.Ordinal);
        List<InboxMessageRecord> added = [];
        List<InboxMessageRecord> removed = [];
        var updated = 0;
        foreach (var message in batch.Upserts)
        {
            if (existing.TryGetValue(message.Id, out var record))
            {
                var before = (record.ContentVersion, InboxTriageStore.ThreadKey(record));
                if (Merge(record, message, preview(message.Id), now, preserveDisposition: triageReported && record.Triage is not null))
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
                var created = Create(ownerId, alias, message, preview(message.Id), now);
                existing.Add(message.Id, created);
                added.Add(created);
                changedThreads.Add(InboxTriageStore.ThreadKey(created));
            }
        }

        var keep = batch.IsFullSnapshot ? batch.Upserts.Select(m => m.Id).ToHashSet(StringComparer.Ordinal) : null;
        foreach (var (id, record) in existing)
        {
            if (!record.PendingFolderHandoff && record.FolderId is null && (batch.Removed.Contains(id) || (keep is not null && !keep.Contains(id))))
            {
                removed.Add(record);
                changedThreads.Add(InboxTriageStore.ThreadKey(record));
            }
        }

        return new InboxBatchChanges(added, removed, updated, changedThreads);
    }

    /// <summary>
    /// Applies a provider copy to a saved message and returns whether it counts as an update. Changed sender, subject or
    /// preview bumps the content version and clears the classification, which described the old content. An unreadable
    /// saved preview can't prove the content is unchanged, so it is replaced and reclassified.
    /// </summary>
    internal static bool Merge(InboxMessageRecord record, InboxMessage message, IDataProtector preview, DateTimeOffset now,
        bool preserveDisposition = false, string? folderId = null, string? folderName = null)
    {
        string? previousPreview = null;
        var previewChanged = record.Preview is null
            ? message.Preview is not null
            : !ProtectedCache.TryUnprotect(preview, record.Preview, out previousPreview) || previousPreview != message.Preview;
        var updated = true;
        if (record.Sender != message.Sender || record.Subject != message.Subject || previewChanged
            || record.FolderId != folderId || record.FolderName != folderName || record.PendingFolderHandoff)
        {
            AdvanceContentVersion(record, preserveDisposition);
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
        record.FolderId = folderId;
        record.FolderName = folderName;
        record.PendingFolderHandoff = false;
        return updated;
    }

    // An approved Gmail archive removed only one label. Keep the latest cached content and the owner's state.
    internal static void ChangeFolder(InboxMessageRecord row, string folderId, string folderName)
    {
        AdvanceContentVersion(row, preserveDisposition: true);
        row.FolderId = folderId;
        row.FolderName = folderName;
        row.TriageStale = row.Triage is not null;
    }

    private static void AdvanceContentVersion(InboxMessageRecord record, bool preserveDisposition)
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
}
