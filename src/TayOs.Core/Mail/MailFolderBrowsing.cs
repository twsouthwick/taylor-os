namespace TayOs.Mail;

public sealed record MailFolderKey(string Alias, string FolderId);

public readonly record struct SavedMailFolderVersion(Guid GrantRevision, long CacheGeneration, Guid WatchId);

public sealed record SavedMailFolder(MailFolderKey Key, string Name, int UnreadCount, bool HasSynced, SavedMailFolderVersion Version);

public sealed record MailFolderPathItem(string Id, string Name);

public sealed record SavedFolderMessage(string Id, string Sender, string Subject, DateTimeOffset ReceivedAt, bool IsRead);

public sealed record SavedFolderPage(IReadOnlyList<SavedFolderMessage> Messages, int Total);

public sealed record SavedFolderReading(SavedFolderMessage Message, string? Text, bool IsPreview);

/// <summary>Read-only browsing in the current owner's mail-readable accounts.</summary>
public interface IMailFolderBrowsing
{
    Task<IReadOnlyList<SavedMailFolder>> ListAsync(CancellationToken ct);
    Task<IReadOnlyList<MailFolderPathItem>?> GetPathAsync(MailFolderKey folder, CancellationToken ct);
    Task<SavedFolderPage> SearchAsync(MailFolderKey folder, string search, int offset, int count, CancellationToken ct);
    Task<SavedFolderReading?> ReadPreviewAsync(MailFolderKey folder, string messageId, CancellationToken ct);
    Task<SavedFolderReading?> ReadAsync(MailFolderKey folder, string messageId, CancellationToken ct);
}
