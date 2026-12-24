using System.Runtime.InteropServices;

namespace TayOs.Mail;

internal sealed record EmbeddingMessage(string ProviderMessageId, int ContentVersion, string Sender, string Subject,
    string? StoredPreview, string Preview);

internal sealed record EmbeddingPage(string LastMessageId, IReadOnlyList<EmbeddingMessage> Pending);

internal interface IMessageEmbeddingStore
{
    Task<EmbeddingPage?> ReadPageAsync(string alias, string? after, string model, int? dimensions, CancellationToken ct);
    Task<int> SavePageAsync(JobLease lease, string alias, string model, int? dimensions,
        IReadOnlyList<EmbeddingMessage> pending, IReadOnlyList<ReadOnlyMemory<float>> vectors, CancellationToken ct);
    Task<IReadOnlyList<SimilarMessage>> FindSimilarMessagesAsync(string alias, string messageId, int limit, CancellationToken ct);
}

/// <summary>Similar Inbox messages, when the server has an embedding service.</summary>
internal sealed class MessageSimilarity(IMessageEmbeddingStore store, MailEmbeddings embeddings) : IMessageSimilarity
{
    public bool Enabled => embeddings.Settings is not null;

    public async Task<IReadOnlyList<SimilarMessage>> FindSimilarMessagesAsync(string alias, string messageId, int limit,
        CancellationToken ct) => Enabled ? await store.FindSimilarMessagesAsync(alias, messageId, limit, ct) : [];
}

internal sealed class MessageEmbeddingStore(IUserDbContextFactory contexts, ProtectedCache cache, MailPlatform platform,
    IDatabaseVectorQueries vectors) : IMessageEmbeddingStore
{
    public async Task<EmbeddingPage?> ReadPageAsync(string alias, string? after, string model, int? dimensions, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        var page = await InboxQueries.ReadableMessages(db, platform).Where(m => m.MailboxAlias == alias
                && (after == null || string.Compare(m.ProviderMessageId, after) > 0))
            .OrderBy(m => m.ProviderMessageId).Take(32)
            .Select(m => new { m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject, m.Preview })
            .ToListAsync(ct);
        if (page.Count == 0)
        {
            return null;
        }

        var ids = page.Select(m => m.ProviderMessageId).ToArray();
        var stored = await db.MessageEmbeddings.AsNoTracking()
            .Where(e => e.MailboxAlias == alias && ids.Contains(e.ProviderMessageId))
            .ToDictionaryAsync(e => e.ProviderMessageId, ct);
        var pending = page.Where(m => NeedsEmbedding(stored.GetValueOrDefault(m.ProviderMessageId), m.ContentVersion, model, dimensions))
            .Select(m => new EmbeddingMessage(m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject, m.Preview,
                InboxStore.ReadPreview(cache, ownerId, alias, m.ProviderMessageId, m.Preview))).ToArray();
        return new EmbeddingPage(page[^1].ProviderMessageId, pending);
    }

    /// <summary>
    /// A message is embedded again when its content, the model or the configured dimensions changed. Without configured
    /// dimensions the provider may change its default size, so every message is refreshed.
    /// </summary>
    internal static bool NeedsEmbedding(MessageEmbedding? stored, int contentVersion, string model, int? dimensions) =>
        stored is null || stored.ContentVersion != contentVersion || stored.Model != model
        || dimensions is null || stored.Dimensions != dimensions;

    /// <summary>Rejects a generator result before any row is written, so an invalid page never commits partially.</summary>
    internal static float[][] ValidateVectors(int pendingCount, IReadOnlyList<ReadOnlyMemory<float>> vectors, int? dimensions)
    {
        if (vectors.Count != pendingCount)
        {
            throw new InvalidOperationException("Embedding generator returned an unexpected number of vectors.");
        }

        var validated = new float[pendingCount][];
        for (var i = 0; i < validated.Length; i++)
        {
            var vector = vectors[i];
            if (vector.Length is < 1 or > 2000 || (dimensions is int expected && vector.Length != expected))
            {
                throw new InvalidOperationException("Embedding generator returned invalid vector dimensions or values.");
            }
            foreach (var value in vector.Span)
            {
                if (!float.IsFinite(value))
                {
                    throw new InvalidOperationException("Embedding generator returned invalid vector dimensions or values.");
                }
            }

            validated[i] = MemoryMarshal.TryGetArray(vector, out var segment)
                && segment.Offset == 0 && segment.Array is { } array && segment.Count == array.Length
                ? array
                : vector.ToArray();
        }
        return validated;
    }

    public async Task<int> SavePageAsync(JobLease lease, string alias, string model, int? dimensions,
        IReadOnlyList<EmbeddingMessage> pending, IReadOnlyList<ReadOnlyMemory<float>> vectors, CancellationToken ct)
    {
        var validated = ValidateVectors(pending.Count, vectors, dimensions);
        var count = 0;
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        if (await platform.LockAsync(lease, db, ct) != JobLeaseState.Held)
        {
            throw new OperationCanceledException("Embedding job lost its lease or was cancelled.");
        }
        if (!await platform.Mailboxes(db).AnyAsync(account => account.Alias == alias, ct))
        {
            throw new JobFailedException("mail_read_required", "Add read mail access for this account before indexing its Inbox.");
        }
        for (var i = 0; i < pending.Count; i++)
        {
            var message = pending[i];
            // Sync can update/delete mail while the embedding service runs. Never save a stale vector.
            if (!await db.InboxMessages.AnyAsync(m => m.MailboxAlias == alias
                && m.ProviderMessageId == message.ProviderMessageId && m.ContentVersion == message.ContentVersion
                && m.Sender == message.Sender && m.Subject == message.Subject && m.Preview == message.StoredPreview, ct))
            {
                continue;
            }
            var values = validated[i];
            var record = await db.MessageEmbeddings.SingleOrDefaultAsync(e =>
                e.MailboxAlias == alias && e.ProviderMessageId == message.ProviderMessageId, ct);
            if (record is null)
            {
                record = new MessageEmbedding { OwnerId = lease.OwnerId, MailboxAlias = alias, ProviderMessageId = message.ProviderMessageId };
                db.MessageEmbeddings.Add(record);
            }
            record.Model = model;
            record.Dimensions = values.Length;
            record.ContentVersion = message.ContentVersion;
            record.Vector = values;
            count++;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return count;
    }

    /// <summary>
    /// The closest messages to one message in the same owner's mailbox, nearest first, with their cosine similarity.
    /// Only vectors of the source's model and size, and of each message's current content, are compared.
    /// </summary>
    public async Task<IReadOnlyList<SimilarMessage>> FindSimilarMessagesAsync(string alias, string messageId, int limit,
        CancellationToken ct)
    {
        var ids = await FindSimilarAsync(alias, messageId, limit, ct);
        if (ids.Count == 0)
        {
            return [];
        }
        await using var db = await contexts.CreateDbContextAsync(ct);
        var source = await Current(db, alias).SingleOrDefaultAsync(e => e.ProviderMessageId == messageId, ct);
        if (source is null)
        {
            return [];
        }
        var rows = await db.MessageEmbeddings.AsNoTracking()
            .Where(e => e.MailboxAlias == alias && ids.Contains(e.ProviderMessageId)
                && e.Model == source.Model && e.Dimensions == source.Dimensions)
            .Join(InboxQueries.ReadableMessages(db, platform).Where(m => m.MailboxAlias == alias), e => new { e.MailboxAlias, e.ProviderMessageId, e.ContentVersion },
                m => new { m.MailboxAlias, m.ProviderMessageId, m.ContentVersion },
                (e, m) => new { m.ProviderMessageId, m.Sender, m.Subject, m.ReceivedAtUtc, e.Vector })
            .ToListAsync(ct);
        var order = ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index, StringComparer.Ordinal);
        return rows.Select(r => CleanupGrouping.CosineSimilarity(source.Vector, r.Vector) is { } similarity
                ? new SimilarMessage(r.ProviderMessageId, r.Sender, r.Subject, r.ReceivedAtUtc, similarity) : null)
            .OfType<SimilarMessage>().OrderBy(m => order[m.MessageId]).ToList();
    }

    private IQueryable<MessageEmbedding> Current(TayOsDbContextBase db, string alias)
    {
        var messages = InboxQueries.ReadableMessages(db, platform);
        return db.MessageEmbeddings.AsNoTracking().Where(e => e.MailboxAlias == alias
            && messages.Any(m => m.MailboxAlias == e.MailboxAlias && m.ProviderMessageId == e.ProviderMessageId
                && m.ContentVersion == e.ContentVersion));
    }

    public async Task<IReadOnlyList<string>> FindSimilarAsync(string alias, string messageId, int limit,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        if (limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        // Only vectors of each message's current content are compared, so a sync never leaves stale matches.
        var source = await Current(db, alias).SingleOrDefaultAsync(e => e.ProviderMessageId == messageId, ct);
        if (source is null)
        {
            return [];
        }
        // Preserve the indexed path's candidate set, including pending handoffs; returned messages still require read access.
        var messagesWithHandoffs = db.InboxMessagesWithHandoffs;
        var candidates = source.Dimensions == 1536
            ? db.MessageEmbeddings.AsNoTracking().Where(e => e.OwnerId == ownerId && e.MailboxAlias == alias && e.Dimensions == 1536
                && messagesWithHandoffs.Any(m => m.OwnerId == e.OwnerId && m.MailboxAlias == e.MailboxAlias
                    && m.ProviderMessageId == e.ProviderMessageId && m.ContentVersion == e.ContentVersion))
            : Current(db, alias).Where(e => e.Dimensions == source.Dimensions);
        candidates = candidates.Where(e => e.ProviderMessageId != messageId && e.Model == source.Model);
        return await vectors.OrderByCosineDistance(candidates, e => e.Vector, source.Vector, source.Dimensions).Take(limit)
            .Select(e => e.ProviderMessageId).ToListAsync(ct);
    }
}
