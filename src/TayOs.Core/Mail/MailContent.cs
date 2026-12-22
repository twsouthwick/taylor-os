namespace TayOs.Mail;

/// <summary>
/// Reads the owner's own messages for Copilot jobs. Implementations must scope every read to
/// <paramref name="ownerId"/> and must not write to the provider.
/// </summary>
public interface IMailContentSource
{
    Task<IReadOnlyList<MailContent>> ReadMessagesAsync(string? connectionAlias, int maxMessages,
        CancellationToken cancellationToken);

    /// <summary>Reads one of the owner's synced messages, or null when the owner has no such message.</summary>
    Task<MailContent?> ReadMessageAsync(string connectionAlias, string messageId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads up to <paramref name="maxMessages"/> of the owner's synced messages in the selected message's thread, oldest
    /// first, or null when the owner has no such message on that connection.
    /// </summary>
    Task<IReadOnlyList<MailContent>?> ReadThreadAsync(string connectionAlias, string messageId, int maxMessages,
        CancellationToken cancellationToken);
}

public sealed record MailContent(string Id, string From, string Subject, string Body)
{
    public DateTimeOffset? ReceivedAt { get; init; }
    public string? ProviderMessageId { get; init; }
    public string? FolderName { get; init; }
}

/// <summary>Saves validated classifications for the owner's own messages. Never writes to the provider.</summary>
public interface IMailClassificationStore
{
    Task SaveAsync(string? connectionAlias, IReadOnlyList<MailClassification> classifications,
        CancellationToken cancellationToken);
}

public sealed record MailClassification(string MessageId, string Subject, MailCategory Category, string Reason,
    MailSuggestion Suggestion = MailSuggestion.Keep);

public enum MailCategory
{
    Reply,
    TakeAction,
    Verify,
    Read,
    None,
    // Saved user feedback, not a classification outcome.
    NotForMe,
    NeedsMe
}

/// <summary>The only cleanup suggestions a classification may return. Suggestions are never applied automatically.</summary>
public enum MailSuggestion
{
    Keep,
    Archive,
    Delete
}
