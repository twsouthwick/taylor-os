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
/// Inbox reads: Mail tab and Today projections, classification input and thread facts. Writes are in InboxStore.cs.
/// </summary>
internal sealed partial class InboxStore
{
    public Task<InboxOverview> GetOverviewAsync(Guid ownerId, CancellationToken ct) => GetOverviewAsync(ownerId, new InboxQuery(), ct);

    public async Task<InboxOverview> GetOverviewAsync(Guid ownerId, InboxQuery query, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await InboxBriefingStore.ReconcileLegacyCorrectionsAsync(db, ownerId, cache, time, null, ct);
        var mailboxes = await InboxQueries.ReadMailboxesAsync(db, ct);
        var filtered = InboxQueries.Filter(db.InboxMessages.AsNoTracking(), query);

        List<InboxGroupPage> groups = [];
        foreach (var group in Enum.GetValues<InboxGroup>())
        {
            groups.Add(await ReadGroupAsync(ownerId, db, filtered, group, query.Sort, query.LimitFor(group), ct));
        }
        var needsYou = await InboxQueries.InGroup(db, db.InboxMessages, InboxGroup.NeedsYou).CountAsync(ct);
        return new InboxOverview(mailboxes, groups, needsYou);
    }

    public async Task<InboxToday> GetTodayAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await InboxBriefingStore.ReconcileLegacyCorrectionsAsync(db, ownerId, cache, time, null, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var mailboxes = await InboxQueries.ReadMailboxesAsync(db, ct, requireMail: true);
        var aliases = mailboxes.Select(mailbox => mailbox.Alias).ToArray();
        var messages = db.InboxMessages.AsNoTracking().Where(message => aliases.Contains(message.MailboxAlias));
        var needsYou = await ReadGroupAsync(ownerId, db, messages, InboxGroup.NeedsYou, InboxSort.Newest, InboxQuery.PageSize, ct);
        await transaction.CommitAsync(ct);
        return new InboxToday(mailboxes, needsYou);
    }

    private async Task<InboxGroupPage> ReadGroupAsync(Guid ownerId, TayOsDbContext db,
        IQueryable<InboxMessageRecord> messages, InboxGroup group,
        InboxSort sort, int limit, CancellationToken ct)
    {
        var all = db.InboxMessages;
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var inGroup = InboxQueries.InGroup(db, messages, group);
        var total = await inGroup.CountAsync(ct);
        var storedPage = await InboxQueries.WithEffectiveAttention(db, InboxQueries.Sort(inGroup, sort).Take(limit))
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
        return await InboxQueries.WithEffectiveAttention(db, messages)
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
}
