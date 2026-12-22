namespace TayOs.Mail;

internal sealed partial class MailFolderStore
{
    public async Task<IReadOnlyList<SavedMailFolder>> ListReadableAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var mailboxes = platform.Mailboxes(db);
        var messages = db.MailFolderMessages;
        return await (from folder in db.WatchedMailFolders.AsNoTracking()
            join mailbox in mailboxes on folder.MailboxAlias equals mailbox.Alias
            orderby folder.MailboxAlias, folder.DisplayName, folder.FolderId
            select new SavedMailFolder(new MailFolderKey(folder.MailboxAlias, folder.FolderId), folder.DisplayName,
                messages.Count(m => m.MailboxAlias == folder.MailboxAlias && m.FolderId == folder.FolderId && !m.IsRead),
                folder.LastSuccessAtUtc != null, new SavedMailFolderVersion(mailbox.Revision, mailbox.CacheGeneration, folder.WatchId)))
            .ToListAsync(ct);
    }

    public async Task<SavedFolderPage> SearchAsync(MailFolderKey folder, string search, int offset, int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        await using var db = await contexts.CreateDbContextAsync(ct);
        var messages = ReadableMessages(db, folder);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + InboxQueries.EscapeLike(search.Trim()) + "%";
            messages = messages.Where(m => EF.Functions.ILike(m.Sender, pattern, "\\") || EF.Functions.ILike(m.Subject, pattern, "\\"));
        }
        var total = await messages.CountAsync(ct);
        var page = await messages.OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId)
            .Skip(offset).Take(count)
            .Select(m => new SavedFolderMessage(m.ProviderMessageId, m.Sender, m.Subject, m.ReceivedAtUtc, m.IsRead))
            .ToListAsync(ct);
        return new(page, total);
    }

    public async Task<SavedFolderReading?> ReadPreviewAsync(MailFolderKey folder, string messageId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var row = await ReadableMessages(db, folder).SingleOrDefaultAsync(m => m.ProviderMessageId == messageId, ct);
        if (row is null)
        {
            return null;
        }
        var preview = row.Preview is not null && ProtectedCache.TryUnprotect(
            cache.ForMailbox(db.RequiredOwnerId, folder.Alias, PreviewField, messageId), row.Preview, out var text) ? text : null;
        return new(new(row.ProviderMessageId, row.Sender, row.Subject, row.ReceivedAtUtc, row.IsRead), preview, IsPreview: true);
    }

    private IQueryable<MailFolderMessageRecord> ReadableMessages(TayOsDbContextBase db, MailFolderKey folder) =>
        db.MailFolderMessages.AsNoTracking().Where(m => m.MailboxAlias == folder.Alias && m.FolderId == folder.FolderId
            && platform.Mailboxes(db).Any(a => a.Alias == m.MailboxAlias));
}
