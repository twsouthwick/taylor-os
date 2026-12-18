namespace TayOs.Services;

public sealed record MailContent(string Id, string From, string Subject, string Body, DateTimeOffset? ReceivedAt = null);

/// <summary>
/// Reads the owner's own messages for Copilot jobs. Implementations must scope every read to
/// <paramref name="ownerId"/> and must not write to the provider.
/// </summary>
public interface IMailContentSource
{
    Task<IReadOnlyList<MailContent>> ReadMessagesAsync(Guid ownerId, string? connectionAlias, int maxMessages,
        CancellationToken cancellationToken);

    /// <summary>Reads one of the owner's synced messages, or null when the owner has no such message.</summary>
    Task<MailContent?> ReadMessageAsync(Guid ownerId, string connectionAlias, string messageId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads up to <paramref name="maxMessages"/> of the owner's synced messages in the selected message's thread, oldest
    /// first, or null when the owner has no such message on that connection.
    /// </summary>
    Task<IReadOnlyList<MailContent>?> ReadThreadAsync(Guid ownerId, string connectionAlias, string messageId, int maxMessages,
        CancellationToken cancellationToken);
}

/// <summary>Saves validated classifications for the owner's own messages. Never writes to the provider.</summary>
public interface IMailClassificationStore
{
    Task SaveAsync(Guid ownerId, string? connectionAlias, IReadOnlyList<MailClassification> classifications,
        CancellationToken cancellationToken);
}
