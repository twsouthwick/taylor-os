
namespace TayOs.Mail;

internal sealed class EffectiveInboxAttention
{
    public required InboxMessageRecord Message { get; init; }
    public MailCategory? Category { get; init; }
    public bool Automatic { get; init; }
}

/// <summary>A mailbox that synced threads can come from, with what Taylor OS knows about its connection.</summary>
internal sealed record InboxThreadConnection(string Alias, string Provider, bool IsConnected, bool NeedsReconnect,
    string? DisplayName, DateTimeOffset? LastSyncedAtUtc);

/// <summary>
/// One synced message's thread facts, from the Inbox, a watched folder or Sent. No preview or body text; those are read with
/// <see cref="IInboxThreadIndex.ReadPreviewsAsync"/> and <see cref="IInboxThreadIndex.ReadBodiesAsync"/>.
/// </summary>
internal sealed record InboxThreadMessage(
    string MailboxAlias, string? ConversationId, string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc,
    bool NeedsYou, bool IsSent = false);

/// <summary>The decrypted, synced preview of one message.</summary>
internal sealed record InboxThreadPreview(string MailboxAlias, string MessageId, string Preview);

/// <summary>One message's saved body, or why it isn't available. <see cref="Text"/> is set only when it is saved.</summary>
internal sealed record InboxThreadBody(string MailboxAlias, string MessageId, ThreadMessageBodyState State, string? Text = null,
    bool Truncated = false);

/// <summary>Owner-scoped, read-only thread facts for <see cref="InboxMessageThreadSource"/>.</summary>
internal interface IInboxThreadIndex
{
    Task<IReadOnlyList<InboxThreadConnection>> ListThreadConnectionsAsync(CancellationToken ct);

    /// <summary>
    /// Lists synced messages on one connection (or all when null). With <paramref name="activeSince"/>, only messages
    /// of threads with a message received at or after it, including that thread's older messages.
    /// </summary>
    Task<IReadOnlyList<InboxThreadMessage>> ListThreadMessagesAsync(string? connectionAlias,
        DateTimeOffset? activeSince, CancellationToken ct);

    /// <summary>Reads the owner's synced previews for the given messages in one query. Missing messages are omitted.</summary>
    Task<IReadOnlyList<InboxThreadPreview>> ReadPreviewsAsync(IReadOnlyCollection<(string MailboxAlias, string MessageId)> messages, CancellationToken ct);

    /// <summary>
    /// Reads the saved bodies of the given messages, with a state for each one. Bodies are returned only for mailboxes that can
    /// still read mail. Use it for a single thread; thread lists don't load bodies.
    /// </summary>
    Task<IReadOnlyList<InboxThreadBody>> ReadBodiesAsync(IReadOnlyCollection<(string MailboxAlias, string MessageId)> messages, CancellationToken ct);
}

/// <summary>
/// Inbox reads: Mail tab and Today projections, classification input and thread facts. Writes are in InboxStore.cs.
/// </summary>
internal sealed partial class InboxStore
{
    public Task<InboxOverview> GetOverviewAsync(CancellationToken ct) => GetOverviewAsync(new InboxQuery(), ct);

    public async Task<InboxOverview> GetOverviewAsync(InboxQuery query, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var mailboxes = await InboxQueries.ReadMailboxesAsync(db, platform, ct);
        var readable = InboxQueries.ReadableMessages(db, platform);
        var filtered = InboxQueries.Filter(readable, query, textQueries);

        List<InboxGroupPage> groups = [];
        foreach (var group in Enum.GetValues<InboxGroup>())
        {
            groups.Add(await ReadGroupAsync(db, filtered, group, query.Sort, query.LimitFor(group), ct));
        }
        var needsYou = await InboxQueries.InGroup(db, platform, readable, InboxGroup.NeedsYou).CountAsync(ct);
        // Watched-folder mail shares the triage index but isn't in the Inbox.
        var (total, inbox) = await ReadPageAsync(db, filtered.Where(m => m.FolderId == null), query.Sort, query.LimitForInbox(), ct);
        return new InboxOverview(mailboxes, groups, needsYou) { Inbox = new(total, inbox) };
    }

    public async Task<InboxMessageView?> GetMessageAsync(string alias, string messageId, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var message = InboxQueries.ReadableMessages(db, platform)
            .Where(m => m.MailboxAlias == alias && m.ProviderMessageId == messageId);
        foreach (var group in Enum.GetValues<InboxGroup>())
        {
            if ((await ReadGroupAsync(db, message, group, InboxSort.Newest, 1, ct)).Messages is [var view])
            {
                return view;
            }
        }
        return null;
    }

    public Task<InboxToday> GetTodayAsync(CancellationToken ct) => ReadTodayAsync(forPaper: false, ct);

    internal Task<InboxToday> ReadForPaperAsync(CancellationToken ct) => ReadTodayAsync(forPaper: true, ct);

    private async Task<InboxToday> ReadTodayAsync(bool forPaper, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var mailboxes = await InboxQueries.ReadMailboxesAsync(db, platform, ct);
        if (forPaper)
            mailboxes = mailboxes.Where(mailbox => platform.AccountMetadata<MailThreadSource>(mailbox.Provider) is not null).ToArray();
        var aliases = mailboxes.Where(mailbox => mailbox.CanReadMail).Select(mailbox => mailbox.Alias).ToArray();
        var messages = db.InboxMessages.AsNoTracking().Where(message => aliases.Contains(message.MailboxAlias));
        var needsYou = await ReadGroupAsync(db, messages, InboxGroup.NeedsYou, InboxSort.Newest, InboxQuery.PageSize, ct);
        await transaction.CommitAsync(ct);
        return new InboxToday(mailboxes, needsYou);
    }

    private async Task<InboxGroupPage> ReadGroupAsync(TayOsDbContextBase db,
        IQueryable<InboxMessageRecord> messages, InboxGroup group,
        InboxSort sort, int limit, CancellationToken ct)
    {
        var (total, page) = await ReadPageAsync(db, InboxQueries.InGroup(db, platform, messages, group), sort, limit, ct);
        return new InboxGroupPage(group, total, page);
    }

    private async Task<(int Total, List<InboxMessageView> Page)> ReadPageAsync(TayOsDbContextBase db,
        IQueryable<InboxMessageRecord> messages, InboxSort sort, int limit, CancellationToken ct)
    {
        var ownerId = db.RequiredOwnerId;
        var all = db.InboxMessages;
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var total = await messages.CountAsync(ct);
        var storedPage = await InboxQueries.WithEffectiveAttention(db, platform, InboxQueries.Sort(messages, sort).Take(limit))
            .Select(row => new InboxMessageView(row.Message.MailboxAlias, row.Message.ProviderMessageId, row.Message.Sender,
                row.Message.Subject, row.Message.ReceivedAtUtc, row.Message.IsRead, row.Message.HandledAtUtc, row.Category,
                row.Automatic && row.Message.TriageStale ? null : row.Message.Suggestion,
                row.Automatic ? null : row.Message.ClassificationRationale,
                // Counts the synced messages in this message's thread, so the tab can offer a thread summary.
                row.Message.ConversationId == null ? 1 : all.Count(o => o.MailboxAlias == row.Message.MailboxAlias
                    && o.ConversationId == row.Message.ConversationId),
                keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey && p.KeepAlways) ? SenderKeep.Always
                    : keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey) ? SenderKeep.Learned
                    : SenderKeep.None) { ContentVersion = row.Message.ContentVersion, FolderName = row.Message.FolderName })
            .ToListAsync(ct);
        var page = storedPage.Select(m => m.Attention == MailCategory.NeedsMe
            ? m with { Rationale = "You marked this as needing you." }
            : m.Rationale is null ? m : m with
        {
            // An unreadable explanation affects only this message; its suggestion is still shown.
            Rationale = ProtectedCache.TryUnprotect(cache.ForMailbox(ownerId, m.MailboxAlias, "rationale", m.MessageId),
                m.Rationale, out var rationale) ? rationale : UnreadableRationale
        }).ToList();
        return (total, page);
    }

    /// <summary>
    /// Returns unhandled messages, unclassified first. Each ID binds the mailbox and content version, so a
    /// classification is saved only for the content that was read.
    /// </summary>
    public async Task<IReadOnlyList<MailContent>> ReadMessagesAsync(string? connectionAlias, int maxMessages,
        CancellationToken cancellationToken)
    {
        await using var db = await user.Data.CreateDbContextAsync(cancellationToken);
        var ownerId = db.RequiredOwnerId;
        var messages = await InboxQueries.ReadableMessages(db, platform)
            .Where(m => m.HandledAtUtc == null && (connectionAlias == null || m.MailboxAlias == connectionAlias))
            .OrderBy(m => m.ClassifiedAtUtc != null).ThenByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId)
            .Take(maxMessages)
            .Select(m => new { m.MailboxAlias, m.ContentVersion, m.ProviderMessageId, m.Sender, m.Subject, m.Preview, m.ReceivedAtUtc, m.FolderName })
            .ToListAsync(cancellationToken);
        return messages.Select(m => new MailContent(ContentId(m.MailboxAlias, m.ContentVersion, m.ProviderMessageId),
            m.Sender, m.Subject, ReadPreview(cache, ownerId, m.MailboxAlias, m.ProviderMessageId, m.Preview))
            { ReceivedAt = m.ReceivedAtUtc, ProviderMessageId = m.ProviderMessageId, FolderName = m.FolderName }).ToList();
    }

    public async Task<MailContent?> ReadMessageAsync(string connectionAlias, string messageId,
        CancellationToken cancellationToken)
    {
        await using var db = await user.Data.CreateDbContextAsync(cancellationToken);
        var ownerId = db.RequiredOwnerId;
        var message = await InboxQueries.ReadableMessages(db, platform)
            .Where(m => m.MailboxAlias == connectionAlias && m.ProviderMessageId == messageId)
            .Select(m => new { m.MailboxAlias, m.ContentVersion, m.ProviderMessageId, m.Sender, m.Subject, m.Preview, m.FolderName })
            .SingleOrDefaultAsync(cancellationToken);
        return message is null ? null : new MailContent(ContentId(message.MailboxAlias, message.ContentVersion, message.ProviderMessageId),
            message.Sender, message.Subject, ReadPreview(cache, ownerId, message.MailboxAlias, message.ProviderMessageId, message.Preview))
            { FolderName = message.FolderName };
    }

    /// <summary>Binds a classification to the mailbox, message and content version that were read.</summary>
    internal static string ContentId(string alias, int contentVersion, string messageId) => InboxContent.Id(alias, contentVersion, messageId);

    /// <summary>
    /// Reads the latest <paramref name="maxMessages"/> synced messages in the selected message's thread on that connection,
    /// oldest first, or null when the owner has no such message. A message without a thread id is its own thread.
    /// </summary>
    public async Task<IReadOnlyList<MailContent>?> ReadThreadAsync(string connectionAlias, string messageId,
        int maxMessages, CancellationToken cancellationToken)
    {
        await using var db = await user.Data.CreateDbContextAsync(cancellationToken);
        var ownerId = db.RequiredOwnerId;
        var selected = await InboxQueries.ReadableMessages(db, platform)
            .Where(m => m.MailboxAlias == connectionAlias && m.ProviderMessageId == messageId)
            .Select(m => new { m.ConversationId })
            .SingleOrDefaultAsync(cancellationToken);
        if (selected is null)
        {
            return null;
        }

        var conversationId = selected.ConversationId;
        var messages = await InboxQueries.ReadableMessages(db, platform)
            .Where(m => m.MailboxAlias == connectionAlias && (conversationId == null
                ? m.ProviderMessageId == messageId : m.ConversationId == conversationId))
            .OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId)
            .Take(Math.Max(1, maxMessages))
            .Select(m => new { m.MailboxAlias, m.ContentVersion, m.ProviderMessageId, m.Sender, m.Subject, m.Preview, m.FolderName })
            .ToListAsync(cancellationToken);
        messages.Reverse();
        return messages.Select(m => new MailContent(ContentId(m.MailboxAlias, m.ContentVersion, m.ProviderMessageId),
            m.Sender, m.Subject, ReadPreview(cache, ownerId, m.MailboxAlias, m.ProviderMessageId, m.Preview))
            { FolderName = m.FolderName }).ToList();
    }

    public async Task<IReadOnlyList<InboxThreadConnection>> ListThreadConnectionsAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var accounts = platform.Accounts(db);
        var unreadable = platform.AccountsWithoutMailRead(db);
        var syncs = db.InboxSyncStates;
        return await db.AccountConnections.AsNoTracking()
            .Where(a => !unreadable.Any(c => c.Alias == a.Alias))
            .OrderBy(a => a.Alias)
            .Select(a => new InboxThreadConnection(a.Alias,
                accounts.Where(c => c.Alias == a.Alias).Select(c => c.Provider).FirstOrDefault() ?? a.Provider,
                accounts.Any(c => c.Alias == a.Alias),
                syncs.Any(s => s.MailboxAlias == a.Alias && s.Status == InboxSyncStatus.Reconnect),
                a.DisplayName,
                syncs.Where(s => s.MailboxAlias == a.Alias).Select(s => s.LastSuccessAtUtc).FirstOrDefault()))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<InboxThreadMessage>> ListThreadMessagesAsync(string? connectionAlias,
        DateTimeOffset? activeSince, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var all = db.InboxMessages;
        var allSent = db.SentMailMessages;
        var messages = ReadableThreadMessages(db)
            .Where(m => connectionAlias == null || m.MailboxAlias == connectionAlias);
        // A sent message also in the Inbox or a watched folder is listed once, from there.
        var sent = ReadableSentMessages(db)
            .Where(m => (connectionAlias == null || m.MailboxAlias == connectionAlias)
                && !all.Any(o => o.MailboxAlias == m.MailboxAlias && o.ProviderMessageId == m.ProviderMessageId));
        if (activeSince is { } since)
        {
            // Keeps every synced message of a thread that had activity in the window, so the thread is complete.
            messages = messages.Where(m => (m.ConversationId == null && m.ReceivedAtUtc >= since)
                || (m.ConversationId != null && (all.Any(o => o.MailboxAlias == m.MailboxAlias
                    && o.ConversationId == m.ConversationId && o.ReceivedAtUtc >= since)
                    || allSent.Any(o => o.MailboxAlias == m.MailboxAlias && o.ConversationId == m.ConversationId && o.ReceivedAtUtc >= since))));
            sent = sent.Where(m => (m.ConversationId == null && m.ReceivedAtUtc >= since)
                || (m.ConversationId != null && (all.Any(o => o.MailboxAlias == m.MailboxAlias
                    && o.ConversationId == m.ConversationId && o.ReceivedAtUtc >= since)
                    || allSent.Any(o => o.MailboxAlias == m.MailboxAlias && o.ConversationId == m.ConversationId && o.ReceivedAtUtc >= since))));
        }
        var received = await InboxQueries.WithEffectiveAttention(db, platform, messages)
            .Select(row => new InboxThreadMessage(row.Message.MailboxAlias, row.Message.ConversationId, row.Message.ProviderMessageId,
                row.Message.Sender, row.Message.Subject, row.Message.ReceivedAtUtc, row.Message.HandledAtUtc == null
                    && row.Category != null && row.Category != MailCategory.None && row.Category != MailCategory.NotForMe,
                allSent.Any(s => s.MailboxAlias == row.Message.MailboxAlias && s.ProviderMessageId == row.Message.ProviderMessageId)))
            .ToListAsync(ct);
        // Sent mail is never triaged, so it never marks a thread as needing the owner.
        var replies = await sent
            .Select(m => new InboxThreadMessage(m.MailboxAlias, m.ConversationId, m.ProviderMessageId, m.Sender, m.Subject,
                m.ReceivedAtUtc, false, true))
            .ToListAsync(ct);
        var seen = received.Select(m => (m.MailboxAlias, m.MessageId)).ToHashSet();
        return [.. received, .. replies.Where(m => seen.Add((m.MailboxAlias, m.MessageId)))];
    }

    public async Task<IReadOnlyList<InboxThreadPreview>> ReadPreviewsAsync(IReadOnlyCollection<(string MailboxAlias, string MessageId)> messages, CancellationToken ct)
    {
        if (messages.Count == 0)
        {
            return [];
        }

        var wanted = messages.ToHashSet();
        var ids = wanted.Select(m => m.MessageId).Distinct(StringComparer.Ordinal).ToList();
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        var stored = await ReadableThreadMessages(db)
            .Where(m => ids.Contains(m.ProviderMessageId))
            .Select(m => new { m.MailboxAlias, m.ProviderMessageId, m.Preview })
            .ToListAsync(ct);
        var sent = await ReadableSentMessages(db)
            .Where(m => ids.Contains(m.ProviderMessageId))
            .Select(m => new { m.MailboxAlias, m.ProviderMessageId, m.Preview })
            .ToListAsync(ct);
        // The queries match on message id only; the same id on another of the owner's mailboxes is dropped here.
        var previews = stored.Where(m => wanted.Contains((m.MailboxAlias, m.ProviderMessageId)))
            .Select(m => new InboxThreadPreview(m.MailboxAlias, m.ProviderMessageId,
                ReadPreview(cache, ownerId, m.MailboxAlias, m.ProviderMessageId, m.Preview)))
            .ToList();
        var seen = previews.Select(p => (p.MailboxAlias, p.MessageId)).ToHashSet();
        previews.AddRange(sent.Where(m => wanted.Contains((m.MailboxAlias, m.ProviderMessageId)) && seen.Add((m.MailboxAlias, m.ProviderMessageId)))
            .Select(m => new InboxThreadPreview(m.MailboxAlias, m.ProviderMessageId,
                m.Preview is not null && ProtectedCache.TryUnprotect(
                    cache.ForMailbox(ownerId, m.MailboxAlias, SentMailStore.PreviewField, m.ProviderMessageId), m.Preview, out var text)
                    ? text! : "")));
        return previews;
    }

    public async Task<IReadOnlyList<InboxThreadBody>> ReadBodiesAsync(IReadOnlyCollection<(string MailboxAlias, string MessageId)> messages,
        CancellationToken ct)
    {
        if (messages.Count == 0)
        {
            return [];
        }

        var wanted = messages.ToHashSet();
        var aliases = wanted.Select(m => m.MailboxAlias).Distinct(StringComparer.Ordinal).ToList();
        var ids = wanted.Select(m => m.MessageId).Distinct(StringComparer.Ordinal).ToList();
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        // Saved bodies are shown only while the account can still read mail; a disconnected source keeps its previews.
        var readable = (await platform.Mailboxes(db).Where(a => aliases.Contains(a.Alias)).Select(a => a.Alias).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var stored = (await db.MessageBodies.AsNoTracking()
                .Where(b => aliases.Contains(b.MailboxAlias) && ids.Contains(b.ProviderMessageId))
                .Select(b => new { b.MailboxAlias, b.ProviderMessageId, b.Status, b.Body, b.Truncated })
                .ToListAsync(ct))
            .Where(b => wanted.Contains((b.MailboxAlias, b.ProviderMessageId)))
            .ToDictionary(b => (b.MailboxAlias, b.ProviderMessageId));
        return [.. wanted.Select(m =>
        {
            if (!readable.Contains(m.MailboxAlias))
            {
                return new InboxThreadBody(m.MailboxAlias, m.MessageId, ThreadMessageBodyState.Unavailable);
            }
            if (!stored.TryGetValue(m, out var body))
            {
                return new InboxThreadBody(m.MailboxAlias, m.MessageId, ThreadMessageBodyState.Pending);
            }
            if (body.Status != MessageBodyStatus.Saved)
            {
                return new InboxThreadBody(m.MailboxAlias, m.MessageId, ThreadMessageBodyState.Failed);
            }
            return body.Body is not null && ProtectedCache.TryUnprotect(
                    cache.ForMailbox(ownerId, m.MailboxAlias, MessageBodyStore.BodyField, m.MessageId), body.Body, out var text)
                ? new InboxThreadBody(m.MailboxAlias, m.MessageId, ThreadMessageBodyState.Saved, text, body.Truncated)
                : new InboxThreadBody(m.MailboxAlias, m.MessageId, ThreadMessageBodyState.Unavailable);
        })];
    }

    private IQueryable<SentMailMessageRecord> ReadableSentMessages(TayOsDbContextBase db)
    {
        var unreadable = platform.AccountsWithoutMailRead(db);
        return db.SentMailMessages.AsNoTracking().Where(message => !unreadable.Any(account => account.Alias == message.MailboxAlias));
    }

    private IQueryable<InboxMessageRecord> ReadableThreadMessages(TayOsDbContextBase db)
    {
        // Preserve saved conversations for disconnected sources. A grant that explicitly lacks mail read is different.
        var unreadable = platform.AccountsWithoutMailRead(db);
        return db.InboxMessages.AsNoTracking().Where(message => !unreadable.Any(account => account.Alias == message.MailboxAlias));
    }

    /// <summary>
    /// Parses a <see cref="ContentId"/>. A malformed ID, or one for a mailbox other than <paramref name="connectionAlias"/>
    /// (when set), is rejected so a classification can't reach other content.
    /// </summary>
    private static bool TryParseContentId(string value, string alias, out int contentVersion, out string messageId)
    {
        (contentVersion, messageId) = (0, "");
        if (value.Length <= alias.Length || value[alias.Length] != ':' || !value.StartsWith(alias, StringComparison.Ordinal))
            return false;

        var suffix = value.AsSpan(alias.Length + 1);
        var separator = suffix.IndexOf(':');
        if (separator <= 0 || separator == suffix.Length - 1 || !int.TryParse(suffix[..separator],
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out contentVersion))
            return false;

        messageId = suffix[(separator + 1)..].ToString();
        return true;
    }

    /// <summary>Unreadable previews read as empty; the next full Inbox refresh replaces them and bumps the content version.</summary>
    internal static string ReadPreview(ProtectedCache cache, Guid ownerId, string alias, string messageId, string? stored) =>
        stored is not null && ProtectedCache.TryUnprotect(cache.ForMailbox(ownerId, alias, "preview", messageId), stored, out var preview)
            ? preview!
            : "";
}
