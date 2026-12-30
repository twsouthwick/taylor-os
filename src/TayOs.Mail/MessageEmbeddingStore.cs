namespace TayOs.Mail;

/// <summary>Similar Inbox messages, when the server has an embedding service.</summary>
internal sealed class MessageSimilarity(MessageEmbeddingStore store, MailEmbeddings embeddings) : IMessageSimilarity
{
    public bool Enabled => embeddings.Settings is not null;

    public async Task<IReadOnlyList<SimilarMessage>> FindSimilarMessagesAsync(string alias, string messageId, int limit,
        CancellationToken ct) => Enabled ? await store.FindSimilarMessagesAsync(alias, messageId, limit, ct) : [];
}

internal sealed class MessageEmbeddingStore(ITayOsUser user, ProtectedCache cache, MailPlatform platform,
    IDatabaseVectorQueries vectors) : IMessageEmbeddingStore
{
    public async Task<IReadOnlyList<EmbeddingMessage>> ReadPageAsync(string alias, string? after, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        var page = await InboxQueries.ReadableMessages(db, platform).Where(m => m.MailboxAlias == alias
                && (after == null || string.Compare(m.ProviderMessageId, after) > 0))
            .OrderBy(m => m.ProviderMessageId).Take(32)
            .Select(m => new { m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject, m.Preview })
            .ToListAsync(ct);
        if (page.Count == 0)
        {
            return [];
        }

        var ids = page.Select(m => m.ProviderMessageId).ToArray();
        var stored = await db.MessageEmbeddings.AsNoTracking()
            .Where(e => e.MailboxAlias == alias && ids.Contains(e.ProviderMessageId))
            .Select(e => new { e.ProviderMessageId, Stamp = new MessageEmbeddingStamp(e.ContentVersion, e.Model, e.Dimensions) })
            .ToDictionaryAsync(e => e.ProviderMessageId, e => e.Stamp, ct);
        return page.Select(m => new EmbeddingMessage(m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject, m.Preview,
            InboxStore.ReadPreview(cache, ownerId, alias, m.ProviderMessageId, m.Preview),
            stored.GetValueOrDefault(m.ProviderMessageId))).ToArray();
    }

    public async Task<int> SavePageAsync(MessageProcessingLease lease, string alias, string model,
        IReadOnlyList<EmbeddingMessage> pending, IReadOnlyList<float[]> vectors, CancellationToken ct)
    {
        var count = 0;
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        if (await platform.LockAsync(new JobLease(lease.OwnerId, lease.JobId, lease.Token), db, ct) != JobLeaseState.Held)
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
            var values = vectors[i];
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
        await using var db = await user.Data.CreateDbContextAsync(ct);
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
        await using var db = await user.Data.CreateDbContextAsync(ct);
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
