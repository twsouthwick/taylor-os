using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal sealed record EmbeddingMessage(string ProviderMessageId, int ContentVersion, string Sender, string Subject,
    string? StoredPreview, string Preview);

internal sealed record EmbeddingPage(string LastMessageId, IReadOnlyList<EmbeddingMessage> Pending);

internal interface IMessageEmbeddingStore
{
    Task<EmbeddingPage?> ReadPageAsync(Guid ownerId, string alias, string? after, string model, int? dimensions, CancellationToken ct);
    Task<int> SavePageAsync(JobLease lease, string alias, string model, int? dimensions,
        IReadOnlyList<EmbeddingMessage> pending, IReadOnlyList<ReadOnlyMemory<float>> vectors, CancellationToken ct);
}

internal sealed class MessageEmbeddingStore(OwnerScopedDbContextFactory contexts, ProtectedCache cache) : IMessageEmbeddingStore
{
    public async Task<EmbeddingPage?> ReadPageAsync(Guid ownerId, string alias, string? after, string model, int? dimensions, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var page = await db.InboxMessages.AsNoTracking().Where(m => m.MailboxAlias == alias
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
        return vectors.Select(vector =>
        {
            var values = vector.ToArray();
            if (values.Length is < 1 or > 2000 || values.Any(v => !float.IsFinite(v))
                || (dimensions is int expected && values.Length != expected))
            {
                throw new InvalidOperationException("Embedding generator returned invalid vector dimensions or values.");
            }
            return values;
        }).ToArray();
    }

    public async Task<int> SavePageAsync(JobLease lease, string alias, string model, int? dimensions,
        IReadOnlyList<EmbeddingMessage> pending, IReadOnlyList<ReadOnlyMemory<float>> vectors, CancellationToken ct)
    {
        var validated = ValidateVectors(pending.Count, vectors, dimensions);
        var count = 0;
        await using var db = await contexts.CreateDbContextAsync(lease.OwnerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, lease.OwnerId, ct);
        if (await lease.LockAsync(db, ct) != JobLeaseState.Held)
        {
            throw new OperationCanceledException("Embedding job lost its lease or was cancelled.");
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
            record.Vector = new Vector(values);
            count++;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return count;
    }

    public async Task<IReadOnlyList<string>> FindSimilarAsync(Guid ownerId, string alias, string messageId, int limit,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        if (limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var source = await db.MessageEmbeddings.AsNoTracking().SingleOrDefaultAsync(e =>
            e.MailboxAlias == alias && e.ProviderMessageId == messageId, ct);
        if (source is null)
        {
            return [];
        }
        if (source.Dimensions == 1536)
        {
            return await db.MessageEmbeddings.FromSql($"""
                SELECT * FROM message_embeddings
                WHERE "OwnerId" = {ownerId} AND "MailboxAlias" = {alias}
                  AND "Model" = {source.Model} AND "Dimensions" = 1536 AND "ProviderMessageId" <> {messageId}
                ORDER BY ("Vector"::vector(1536)) <=> {source.Vector}
                LIMIT {limit}
                """).Select(e => e.ProviderMessageId).ToListAsync(ct);
        }
        return await db.MessageEmbeddings.AsNoTracking()
            .Where(e => e.MailboxAlias == alias && e.ProviderMessageId != messageId
                && e.Model == source.Model && e.Dimensions == source.Dimensions)
            .OrderBy(e => e.Vector.CosineDistance(source.Vector)).Take(limit)
            .Select(e => e.ProviderMessageId).ToListAsync(ct);
    }
}
