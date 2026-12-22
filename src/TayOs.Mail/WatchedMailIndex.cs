namespace TayOs.Mail;

/// <summary>
/// Maintains the single per-message row used by triage and cleanup. The per-folder cache still owns all memberships,
/// including overlapping Gmail labels. Both are updated in the same owner-locked transaction.
/// </summary>
internal static class WatchedMailIndex
{
    internal sealed record Membership(MailFolderMessageRecord Message, string Name);

    internal static async Task<ILookup<string, Membership>> ReadAsync(TayOsDbContextBase db, string alias,
        IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return Array.Empty<Membership>().ToLookup(m => m.Message.ProviderMessageId);

        var rows = await (from message in db.MailFolderMessages.AsNoTracking()
            join folder in db.WatchedMailFolders.AsNoTracking()
                on new { message.OwnerId, message.MailboxAlias, message.FolderId }
                equals new { folder.OwnerId, folder.MailboxAlias, folder.FolderId }
            where message.MailboxAlias == alias && ids.Contains(message.ProviderMessageId)
            orderby folder.FolderId
            select new Membership(message, folder.DisplayName)).ToArrayAsync(ct);
        return rows.ToLookup(m => m.Message.ProviderMessageId, StringComparer.Ordinal);
    }

    // Keep the current source while it still applies; otherwise use the first watched membership.
    internal static Membership? Choose(IEnumerable<Membership> memberships, string? currentFolder) =>
        memberships.FirstOrDefault(m => m.Message.FolderId == currentFolder) ?? memberships.FirstOrDefault();

    internal static InboxMessage ToInboxMessage(ProtectedCache cache, Membership membership)
    {
        var row = membership.Message;
        var preview = row.Preview is not null && ProtectedCache.TryUnprotect(
            cache.ForMailbox(row.OwnerId, row.MailboxAlias, MailFolderStore.PreviewField, row.ProviderMessageId), row.Preview, out var text)
            ? text : null;
        return new(row.ProviderMessageId, row.Sender, row.Subject, row.ReceivedAtUtc, row.IsRead, preview, row.ConversationId);
    }

    internal static async Task RefreshAsync(TayOsDbContextBase db, ProtectedCache cache, string alias, DateTimeOffset now,
        IReadOnlyCollection<string> ids, IReadOnlySet<string> noLongerInInbox, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var owner = db.RequiredOwnerId;
        var rows = await db.InboxMessages.Where(m => m.MailboxAlias == alias && ids.Contains(m.ProviderMessageId))
            .ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);
        var memberships = await ReadAsync(db, alias, ids, ct);
        var triage = await db.InboxTriageStates.SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);
        var threads = new HashSet<string>(StringComparer.Ordinal);
        List<InboxMessageRecord> removed = [];
        foreach (var id in ids)
        {
            var row = rows.GetValueOrDefault(id);
            if (row is { FolderId: null } && !noLongerInInbox.Contains(id)) continue;
            if (Choose(memberships[id], row?.FolderId) is not { } membership)
            {
                if (row is not null)
                {
                    removed.Add(row);
                    threads.Add(InboxTriageStore.ThreadKey(row));
                }
                continue;
            }

            var message = ToInboxMessage(cache, membership);
            var preview = cache.ForMailbox(owner, alias, "preview", id);
            if (row is null)
            {
                row = InboxMessageMerge.Create(owner, alias, message, preview, now);
                row.FolderId = membership.Message.FolderId;
                row.FolderName = membership.Name;
                db.InboxMessages.Add(row);
                threads.Add(InboxTriageStore.ThreadKey(row));
            }
            else
            {
                var before = (row.ContentVersion, InboxTriageStore.ThreadKey(row));
                InboxMessageMerge.Merge(row, message, preview, now, triage?.ReportId is not null && row.Triage is not null,
                    membership.Message.FolderId, membership.Name);
                var after = (row.ContentVersion, InboxTriageStore.ThreadKey(row));
                if (before != after)
                {
                    threads.Add(before.Item2);
                    threads.Add(after.Item2);
                }
            }
        }

        db.InboxMessages.RemoveRange(removed);
        if (triage is not null && threads.Count > 0)
        {
            if (triage.ConsentId is not null && triage.SyncId is not null) triage.SyncId = Guid.NewGuid();
            await InboxTriageStore.InvalidateAsync(db, cache, triage, threads, removed, ct);
        }
        await db.SaveChangesAsync(ct);
    }
}
