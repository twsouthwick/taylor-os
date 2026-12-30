using TayOs.Services;

namespace TayOs.Mail;

/// <summary>The job lease to check. Its owner must match the opened store's owner.</summary>
public readonly record struct MessageProcessingLease(Guid OwnerId, Guid JobId, Guid? Token);

/// <summary>The opened owner's saved digest. Replacing it requires a current job lease.</summary>
public interface IMessageDigestStore : IMessageDigests
{
    Task SaveAsync(MessageProcessingLease lease, MessageDigest digest, CancellationToken ct);
}

public sealed record MessageEmbeddingStamp(int ContentVersion, string Model, int Dimensions);

/// <summary>A readable Inbox message and the stamp of its index entry, if one exists. Text is untrusted.</summary>
/// <param name="StoredPreview">The opaque stored value copied back unchanged for the content check at write time.</param>
public sealed record EmbeddingMessage(string ProviderMessageId, int ContentVersion, string Sender, string Subject,
    string? StoredPreview, string Preview, MessageEmbeddingStamp? Indexed = null);

/// <summary>The opened owner's Inbox indexing store. The write rechecks the lease, access and exact source content.</summary>
public interface IMessageEmbeddingStore
{
    /// <summary>Returns a bounded page in ascending message ID order, strictly after the supplied ID.</summary>
    Task<IReadOnlyList<EmbeddingMessage>> ReadPageAsync(string alias, string? after, CancellationToken ct);
    Task<int> SavePageAsync(MessageProcessingLease lease, string alias, string model, IReadOnlyList<EmbeddingMessage> pending,
        IReadOnlyList<float[]> vectors, CancellationToken ct);
}

public enum MessageBodyStatus { Saved, Failed, NotFound }

/// <summary>One body read. <paramref name="Text"/> is set only when it was read.</summary>
public sealed record MessageBodyRead(string MessageId, MessageBodyStatus Status, string? Text = null);

/// <summary>Backfills synced bodies for the opened owner, under the current grant revision and job lease.</summary>
public interface IMessageBodyStore
{
    Task<IReadOnlyList<string>> ListPendingAsync(string alias, int max, CancellationToken ct);
    Task<InboxWriteResult> CheckAsync(string alias, InboxWriteFence fence, CancellationToken ct);
    Task<InboxWriteResult> SaveAsync(string alias, IReadOnlyList<MessageBodyRead> reads, InboxWriteFence fence,
        CancellationToken ct);
}
