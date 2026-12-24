namespace TayOs.Mail;

/// <summary>
/// One provider mail folder: an Outlook mail folder or a Gmail label. Gmail labels nest by <c>/</c>, so a nested label's
/// <see cref="DisplayName"/> is its last segment. Counts are null where the provider doesn't list them.
/// </summary>
/// <param name="CannotWatchReason">Why the folder can't be watched, such as Gmail's Spam and Trash; null when it can.</param>
public sealed record MailFolder(string Id, string DisplayName, string? ParentId, bool HasChildren, bool IsInbox = false,
    string? CannotWatchReason = null, int? UnreadCount = null, int? TotalCount = null)
{
    /// <summary>Whether the folder can be chosen for sync. The Inbox is always synced, so it isn't chosen.</summary>
    public bool CanWatch => !IsInbox && CannotWatchReason is null;
}

/// <summary>
/// One message read from a folder, with every folder the provider lists it in. An Outlook message is in exactly one folder;
/// a Gmail message can carry several labels.
/// </summary>
public sealed record MailFolderMessage(InboxMessage Message, IReadOnlyList<string> FolderIds);

/// <summary>
/// One page of a folder's changes, like <see cref="InboxChanges"/>. Continue with <see cref="NextCursor"/> while
/// <see cref="HasMore"/> is true; only the cursor of the final page is a resumable cursor.
/// </summary>
public sealed record MailFolderChanges(
    IReadOnlyList<MailFolderMessage> Upserts, IReadOnlyList<string> Removed, string NextCursor, bool HasMore, bool IsFullSnapshot)
{
    /// <inheritdoc cref="InboxChanges.RemovedFromAllFolders"/>
    public IReadOnlyList<string> RemovedFromAllFolders { get; init; } = [];
}

/// <summary>
/// Lists an account's folder tree and reads one folder's changes from its own cursor: Graph delta per folder, or Gmail history
/// filtered by label. It only issues provider reads. A rejected token is refreshed once and the request sent again.
/// </summary>
public interface IMailFoldersFeature
{
    /// <summary>The direct children of <paramref name="parentId"/>, or the top-level folders when it is null.</summary>
    /// <exception cref="Accounts.AccountProviderException">The provider failed or the account needs to be reconnected.</exception>
    Task<IReadOnlyList<MailFolder>> ListAsync(string? parentId, CancellationToken ct);

    /// <summary>All folders in one provider read, or null when the provider lists folders one level at a time.</summary>
    Task<IReadOnlyList<MailFolder>?> ListTreeAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MailFolder>?>(null);

    /// <summary>One folder by ID, or null when it doesn't exist.</summary>
    Task<MailFolder?> GetAsync(string folderId, CancellationToken ct);

    /// <summary>
    /// Reads <paramref name="folderId"/>'s changes from <paramref name="cursor"/>, or a bounded snapshot without one. A
    /// folder that no longer exists fails with <see cref="Accounts.AccountProviderFailure.NotFound"/>.
    /// </summary>
    Task<MailFolderChanges> ReadChangesAsync(string folderId, string? cursor, CancellationToken ct);

    /// <summary>
    /// The ID that <see cref="ReadChangesAsync"/> accepts for the account's Sent folder, or null when the provider has none.
    /// Sent mail is saved for conversation threads only, apart from the Inbox and watched folders that triage and cleanup use.
    /// </summary>
    string? SentFolderId => null;
}

/// <summary>A provider folder and whether the owner watches it. The Inbox is always synced.</summary>
public sealed record MailFolderEntry(MailFolder Folder, bool IsWatched);

/// <summary>A folder the owner chose to sync, with its own sync freshness.</summary>
public sealed record WatchedMailFolder(string Id, string DisplayName, InboxSyncStatus Status, DateTimeOffset? LastSuccessAtUtc,
    string? LastError);

public enum MailFolderWatchResult { Saved, AccountNotFound, MailReadRequired, FolderNotFound, CannotWatch }

/// <summary>
/// Reads an account's folder tree and saves which folders sync beyond the Inbox, per account in the current user scope.
/// Existing accounts sync only the Inbox until folders are chosen. Unwatching a folder stops its sync and removes its saved
/// messages. It never writes to the provider.
/// </summary>
public interface IMailFolderSelection
{
    /// <summary>
    /// The direct children of <paramref name="parentId"/> (top-level folders when null), each with whether it's watched.
    /// Null when the account is missing, can't read mail or its provider has no folders.
    /// </summary>
    Task<IReadOnlyList<MailFolderEntry>?> ListAsync(string alias, string? parentId, CancellationToken ct);

    /// <summary>The account's watched folders, ordered by name.</summary>
    Task<IReadOnlyList<WatchedMailFolder>> GetWatchedAsync(string alias, CancellationToken ct);

    /// <summary>
    /// Watches or unwatches one folder. Watching checks the folder with the provider; unwatching needs no provider call.
    /// </summary>
    Task<MailFolderWatchResult> SetWatchedAsync(string alias, string folderId, bool watched, CancellationToken ct);
}
