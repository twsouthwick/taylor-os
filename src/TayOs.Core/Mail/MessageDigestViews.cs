using TayOs.Services;

namespace TayOs.Mail;

/// <summary>The owner's Taylor OS-only mark on an action item.</summary>
public enum ActionItemState { Open, Done, Dismissed }

/// <summary>A message near another in the same mailbox. Sender and subject are untrusted provider text.</summary>
public sealed record SimilarMessage(string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc, double Similarity);

/// <summary>The current owner's saved Messages digest and their marks on its action items.</summary>
public interface IMessageDigests
{
    /// <summary>Reads the owner's last good digest, or null when none was saved.</summary>
    Task<MessageDigest?> ReadAsync(CancellationToken ct);

    /// <summary>The owner's done and dismissed marks by item key. Open items have none.</summary>
    Task<IReadOnlyDictionary<string, ActionItemState>> ReadActionItemStatesAsync(CancellationToken ct);

    /// <summary>
    /// Marks one of the owner's current action items. It changes Taylor OS state only. False when the owner's digest has
    /// no item with that key.
    /// </summary>
    Task<bool> SetActionItemStateAsync(string itemKey, ActionItemState state, DateTimeOffset at, CancellationToken ct);
}

/// <summary>Finds Inbox messages similar in meaning, when the server has an embedding service.</summary>
public interface IMessageSimilarity
{
    bool Enabled { get; }

    Task<IReadOnlyList<SimilarMessage>> FindSimilarMessagesAsync(string alias, string messageId, int limit, CancellationToken ct);
}
