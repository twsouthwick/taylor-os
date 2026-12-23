namespace TayOs.Mail;

/// <summary>
/// One message an agentic cleanup turn may see. Sender, subject and preview are untrusted provider text. Similarity is
/// set only for search results.
/// </summary>
internal sealed record CleanupAgentMessage(string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc,
    MailSuggestion? Suggestion, string Preview, double? Similarity = null);

/// <summary>How many eligible messages one sender has in the mailbox. Sender and subject are untrusted provider text.</summary>
internal sealed record CleanupAgentSender(string SenderKey, string Sender, int Count, string LatestSubject,
    DateTimeOffset OldestAtUtc, DateTimeOffset NewestAtUtc);

/// <summary>
/// Narrows a group: <paramref name="Sender"/> is an address, or a domain starting with "@"; <paramref name="SubjectContains"/>
/// matches case-insensitively; <paramref name="ReceivedBefore"/> keeps older mail.
/// </summary>
internal sealed record CleanupAgentFilter(string? Sender, string? SubjectContains, DateTimeOffset? ReceivedBefore);

internal sealed record CleanupAgentPage(int Total, IReadOnlyList<CleanupAgentMessage> Messages);

/// <summary>
/// The read-only view of one owner's mailbox that agentic cleanup tools use. Every read is scoped to the owner and one
/// connection, and returns only mail a cleanup plan may include (<see cref="CleanupEligibility.Eligible"/>): never mail that
/// needs the owner, is handled or comes from a kept sender. Nothing here writes, and full message bodies are never read.
/// </summary>
internal interface ICleanupAgentMail
{
    Task<IReadOnlyList<CleanupAgentSender>> ListSendersAsync(string alias, SemanticCleanupOptions? semantic, int limit,
        CancellationToken ct);

    Task<CleanupAgentPage> ListGroupAsync(string alias, SemanticCleanupOptions? semantic, CleanupAgentFilter filter,
        int limit, CancellationToken ct);

    Task<IReadOnlyList<CleanupAgentMessage>> FindSimilarAsync(string alias, SemanticCleanupOptions? semantic,
        string messageId, int limit, CancellationToken ct);
}

internal sealed class CleanupAgentStore(IUserDbContextFactory contexts, ProtectedCache cache, MailPlatform platform,
    IDatabaseTextQueries textQueries)
    : ICleanupAgentMail
{
    internal const int PreviewLength = 200;

    public async Task<IReadOnlyList<CleanupAgentSender>> ListSendersAsync(string alias, SemanticCleanupOptions? semantic,
        int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // One row per sender, with its latest subject picked in PostgreSQL so only the overview rows are read.
        var eligible = await CleanupEligibility.EligibleAsync(db, platform, alias, semantic, ct);
        var senders = await eligible
            .GroupBy(m => m.SenderKey)
            .Select(g => new
            {
                g.Key, Count = g.Count(), Sender = g.Max(m => m.Sender), Oldest = g.Min(m => m.ReceivedAtUtc),
                Newest = g.Max(m => m.ReceivedAtUtc),
                LatestSubject = g.OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId).Select(m => m.Subject).FirstOrDefault()
            })
            .OrderByDescending(g => g.Count).ThenBy(g => g.Key).Take(limit).ToListAsync(ct);
        return senders.Select(s => new CleanupAgentSender(s.Key, s.Sender ?? "", s.Count, s.LatestSubject ?? "",
            s.Oldest, s.Newest)).ToList();
    }

    public async Task<CleanupAgentPage> ListGroupAsync(string alias, SemanticCleanupOptions? semantic,
        CleanupAgentFilter filter, int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        var messages = await CleanupEligibility.EligibleAsync(db, platform, alias, semantic, ct);
        if (filter.Sender?.Trim().ToLowerInvariant() is { Length: > 0 } sender)
        {
            messages = sender.StartsWith('@') ? messages.Where(m => m.SenderKey.EndsWith(sender)) : messages.Where(m => m.SenderKey == sender);
        }
        if (filter.SubjectContains?.Trim() is { Length: > 0 } subject)
        {
            var pattern = "%" + InboxQueries.EscapeLike(subject) + "%";
            // Keep the cleanup filter's existing LIKE escape behavior, distinct from Inbox and folder search.
            messages = textQueries.WhereCaseInsensitiveLike(messages, pattern, escapeCharacter: null, m => m.Subject);
        }
        if (filter.ReceivedBefore is { } before)
        {
            messages = messages.Where(m => m.ReceivedAtUtc < before);
        }
        var total = await messages.CountAsync(ct);
        var page = await messages.OrderBy(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId).Take(limit)
            .Select(m => new { m.ProviderMessageId, m.Sender, m.Subject, m.ReceivedAtUtc, m.Suggestion, m.Preview }).ToListAsync(ct);
        return new CleanupAgentPage(total, page.Select(m => new CleanupAgentMessage(m.ProviderMessageId, m.Sender, m.Subject,
            m.ReceivedAtUtc, m.Suggestion, Preview(ownerId, alias, m.ProviderMessageId, m.Preview))).ToList());
    }

    public async Task<IReadOnlyList<CleanupAgentMessage>> FindSimilarAsync(string alias, SemanticCleanupOptions? semantic,
        string messageId, int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        var messages = db.InboxMessages;
        var source = await db.MessageEmbeddings.AsNoTracking()
            .Where(e => e.MailboxAlias == alias && e.ProviderMessageId == messageId
                && messages.Any(m => m.MailboxAlias == e.MailboxAlias && m.ProviderMessageId == e.ProviderMessageId
                    && m.ContentVersion == e.ContentVersion))
            .Select(e => new { e.Model, e.Dimensions, e.Vector }).SingleOrDefaultAsync(ct);
        if (source is null)
        {
            return [];
        }

        // Eligibility is part of the query, so the limit counts only mail a plan may include.
        var eligible = await CleanupEligibility.EligibleAsync(db, platform, alias, semantic, ct);
        var rows = await db.MessageEmbeddings.AsNoTracking()
            .Where(e => e.MailboxAlias == alias && e.ProviderMessageId != messageId && e.Model == source.Model
                && e.Dimensions == source.Dimensions)
            .Join(eligible,
                e => new { e.MailboxAlias, e.ProviderMessageId, e.ContentVersion },
                m => new { m.MailboxAlias, m.ProviderMessageId, m.ContentVersion },
                (e, m) => new { Distance = IDatabaseVectorQueries.CosineDistance(e.Vector, source.Vector), m.ProviderMessageId, m.Sender, m.Subject,
                    m.ReceivedAtUtc, m.Suggestion, m.Preview })
            .OrderBy(r => r.Distance).ThenBy(r => r.ProviderMessageId).Take(limit).ToListAsync(ct);
        return rows.Select(r => new CleanupAgentMessage(r.ProviderMessageId, r.Sender, r.Subject, r.ReceivedAtUtc, r.Suggestion,
            Preview(ownerId, alias, r.ProviderMessageId, r.Preview), Math.Clamp(1 - r.Distance, 0, 1))).ToList();
    }

    private string Preview(Guid ownerId, string alias, string messageId, string? stored) =>
        InboxText.Clean(InboxStore.ReadPreview(cache, ownerId, alias, messageId, stored), PreviewLength);
}
