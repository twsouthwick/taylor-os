
namespace TayOs.Mail;

/// <summary>
/// Shared Inbox query composition. Grouping, filtering, sorting and the effective attention after automatic triage
/// run in the database, so the Mail tab, Today, briefings and cleanup plans page and count the same rows.
/// </summary>
internal static class InboxQueries
{
    internal static async Task<IReadOnlyList<InboxMailboxView>> ReadMailboxesAsync(TayOsDbContextBase db, MailPlatform platform,
        CancellationToken ct, bool requireMail = false)
    {
        var mailboxes = await platform.Accounts(db)
            .Where(a => !requireMail || ConnectedAccountState.HasAccess(a.AccessIds, MailAccountAccess.ReadId))
            .OrderBy(a => a.Provider).ThenBy(a => a.DisplayName).ThenBy(a => a.Alias)
            .Select(a => new { ConnectionId = a.Alias, a.Provider, a.DisplayName, a.Access })
            .ToListAsync(ct);
        var states = await db.InboxSyncStates.AsNoTracking().ToDictionaryAsync(s => s.MailboxAlias, ct);
        return mailboxes.Select(a =>
        {
            var canRead = a.Access.Contains(MailAccountAccess.Read);
            var state = canRead ? states.GetValueOrDefault(a.ConnectionId) : null;
            return new InboxMailboxView(a.ConnectionId, a.Provider, a.DisplayName ?? "Connected account",
                state?.Status ?? InboxSyncStatus.NeverSynced, state?.LastSuccessAtUtc, state?.LastAttemptAtUtc, state?.LastError,
                a.Access.Contains(MailAccountAccess.Write)) { CanReadMail = canRead };
        }).ToList();
    }

    internal static IQueryable<InboxMessageRecord> ReadableMessages(TayOsDbContextBase db, MailPlatform platform) =>
        db.InboxMessages.AsNoTracking().Where(message => platform.Mailboxes(db).Any(account => account.Alias == message.MailboxAlias));

    // Mirrors InboxMessageView.Group so grouping, counting and paging happen in the database. A keep rule moves a sender's
    // suggested cleanup to Left alone, but never hides mail that needs the owner.
    internal static IQueryable<InboxMessageRecord> InGroup(TayOsDbContextBase db, MailPlatform platform,
        IQueryable<InboxMessageRecord> messages, InboxGroup group)
    {
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var rows = WithEffectiveAttention(db, platform, messages);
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

    internal static IQueryable<EffectiveInboxAttention> WithEffectiveAttention(TayOsDbContextBase db, MailPlatform platform,
        IQueryable<InboxMessageRecord> messages)
    {
        var current = InboxTriageStore.CurrentReports(db, platform).Select(s => s.MailboxAlias);
        return messages.Select(m => new { Message = m, Automatic = m.Triage != null && current.Contains(m.MailboxAlias) })
            .Select(row => new EffectiveInboxAttention
            {
                Message = row.Message,
                Automatic = row.Automatic,
                Category = !row.Automatic || row.Message.Attention == MailCategory.NeedsMe || row.Message.Attention == MailCategory.NotForMe
                    ? row.Message.Attention : row.Message.TriageNeedsYouGrant != null ? MailCategory.Read : MailCategory.None
            });
    }

    /// <summary>Applies the Mail tab filters. Search matches sender or subject, case-insensitively and literally.</summary>
    internal static IQueryable<InboxMessageRecord> Filter(IQueryable<InboxMessageRecord> messages, InboxQuery query,
        IDatabaseTextQueries textQueries)
    {
        if (!string.IsNullOrEmpty(query.Mailbox))
        {
            messages = messages.Where(m => m.MailboxAlias == query.Mailbox);
        }
        if (query.UnreadOnly)
        {
            messages = messages.Where(m => !m.IsRead);
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var pattern = "%" + EscapeLike(query.Search.Trim()) + "%";
            messages = textQueries.WhereCaseInsensitiveLike(messages, pattern, "\\", m => m.Sender, m => m.Subject);
        }
        return messages;
    }

    internal static IQueryable<InboxMessageRecord> Sort(IQueryable<InboxMessageRecord> messages, InboxSort sort) => (sort switch
    {
        InboxSort.Oldest => messages.OrderBy(m => m.ReceivedAtUtc),
        InboxSort.Sender => messages.OrderBy(m => m.Sender).ThenByDescending(m => m.ReceivedAtUtc),
        InboxSort.Subject => messages.OrderBy(m => m.Subject).ThenByDescending(m => m.ReceivedAtUtc),
        _ => messages.OrderByDescending(m => m.ReceivedAtUtc)
    }).ThenBy(m => m.MailboxAlias).ThenBy(m => m.ProviderMessageId);

    internal static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}
