namespace TayOs.Services;

public sealed record MailContent(string Id, string From, string Subject, string Body);

/// <summary>
/// Reads the owner's own messages for Copilot jobs. Implementations must scope every read to
/// <paramref name="ownerId"/> and must not write to the provider.
/// </summary>
public interface IMailContentSource
{
    Task<IReadOnlyList<MailContent>> ReadMessagesAsync(Guid ownerId, string? connectionAlias, int maxMessages,
        CancellationToken cancellationToken);
}

/// <summary>Saves validated classifications for the owner's own messages. Never writes to the provider.</summary>
public interface IMailClassificationStore
{
    Task SaveAsync(Guid ownerId, string? connectionAlias, IReadOnlyList<MailClassification> classifications,
        CancellationToken cancellationToken);
}
