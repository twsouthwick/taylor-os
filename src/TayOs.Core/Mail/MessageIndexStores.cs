using TayOs.Services;

namespace TayOs.Mail;

/// <summary>The job attempt whose lease must still be held when a digest or index job saves.</summary>
public readonly record struct MailJobLease(Guid OwnerId, Guid JobId, Guid? Token);

/// <summary>
/// The current owner's saved Messages digest as the digest job reads and replaces it. Generated text is untrusted model
/// output and is shown only as content.
/// </summary>
public interface IMessageDigestStore : IMessageDigests
{
    /// <summary>
    /// Replaces the owner's digest while <paramref name="lease"/> still holds its job, or throws
    /// <see cref="OperationCanceledException"/>. Threads whose connection was removed or can no longer read mail are dropped,
    /// and saving the same job's digest again leaves one copy.
    /// </summary>
    Task SaveAsync(MailJobLease lease, MessageDigest digest, CancellationToken ct);
}

/// <summary>The model, vector size and message content a saved vector was made from.</summary>
public sealed record StoredEmbedding(string Model, int Dimensions, int ContentVersion);

/// <summary>
/// One synced Inbox message the semantic index may embed. Sender, subject and <paramref name="Preview"/> are untrusted
/// provider text. <paramref name="StoredPreview"/> is the saved form of the preview, which a save compares so a vector is
/// never kept for content that changed. <paramref name="Stored"/> describes the message's saved vector, if it has one.
/// </summary>
public sealed record EmbeddingMessage(string ProviderMessageId, int ContentVersion, string Sender, string Subject,
    string? StoredPreview, string Preview, StoredEmbedding? Stored = null);

/// <summary>One bounded page of a mailbox's readable Inbox messages, in provider id order.</summary>
public sealed record EmbeddingPage(string LastMessageId, IReadOnlyList<EmbeddingMessage> Messages);

/// <summary>The current owner's semantic Inbox vectors as the index job reads and saves them.</summary>
public interface IMessageEmbeddingStore
{
    /// <summary>
    /// Reads the next page of <paramref name="alias"/>'s readable Inbox messages after <paramref name="after"/>, with each
    /// message's saved vector details. Null when there are no more.
    /// </summary>
    Task<EmbeddingPage?> ReadPageAsync(string alias, string? after, CancellationToken ct);

    /// <summary>
    /// Saves one vector per message while <paramref name="lease"/> holds its job, or throws
    /// <see cref="OperationCanceledException"/>. A message whose content changed since it was read is skipped. Returns how
    /// many vectors were saved.
    /// </summary>
    Task<int> SavePageAsync(MailJobLease lease, string alias, string model, IReadOnlyList<EmbeddingMessage> messages,
        IReadOnlyList<float[]> vectors, CancellationToken ct);
}

public enum MessageBodyStatus { Saved, Failed, NotFound }

/// <summary>One body read to save. <paramref name="Text"/> is untrusted provider text, set only when it was read.</summary>
public sealed record MessageBodyRead(string MessageId, MessageBodyStatus Status, string? Text = null);

/// <summary>A body read stopped because its write fence no longer holds.</summary>
public sealed class MessageBodyFenceException(InboxWriteResult result) : Exception("The body read is no longer authorized.")
{
    public InboxWriteResult Result { get; } = result;
}

/// <summary>
/// The current owner's saved message bodies as sync backfills them. A body is saved only while its message is synced and
/// the sync's fence holds, and a saved body is never replaced by a failure. Nothing here contacts a provider.
/// </summary>
public interface IMessageBodyStore
{
    /// <summary>The newest synced messages on <paramref name="alias"/> without a body, including failed reads due again.</summary>
    Task<IReadOnlyList<string>> ListPendingAsync(string alias, int max, CancellationToken ct);

    /// <summary>Throws <see cref="MessageBodyFenceException"/> unless <paramref name="fence"/> still holds.</summary>
    Task CheckAsync(string alias, InboxWriteFence fence, CancellationToken ct);

    /// <summary>Saves the reads while <paramref name="fence"/> holds. Reads for messages no longer synced are dropped.</summary>
    Task<InboxWriteResult> SaveAsync(string alias, IReadOnlyList<MessageBodyRead> reads, InboxWriteFence fence,
        CancellationToken ct);
}
