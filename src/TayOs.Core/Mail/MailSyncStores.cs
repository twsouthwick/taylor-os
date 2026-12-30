using TayOs.Models;

namespace TayOs.Mail;

/// <summary>
/// The connection revision and job attempt that must still be current when a sync saves.
/// The owner identifies the lease to check; it does not select whose store is written.
/// </summary>
public sealed record InboxWriteFence(Guid? GrantRevision, Guid OwnerId, Guid JobId, Guid? LeaseToken);

public enum InboxWriteResult { Saved, ConnectionChanged, CancelRequested, LeaseLost }

public sealed record InboxApplyResult(InboxWriteResult Result, int Added = 0, int Updated = 0, int Removed = 0);

/// <summary>Changes read from the provider in one sync, applied atomically.</summary>
public sealed record InboxSyncBatch(
    IReadOnlyCollection<InboxMessage> Upserts, IReadOnlyCollection<string> Removed, bool IsFullSnapshot, string Cursor, bool CursorReset)
{
    public Guid? TriageConsentId { get; init; }
    public IReadOnlySet<string> RemovedFromAllFolders { get; init; } = new HashSet<string>();
}

/// <summary>Inbox persistence for the current owner. It never writes to the provider.</summary>
public interface IInboxStore
{
    Task<InboxOverview> GetOverviewAsync(InboxQuery query, CancellationToken ct);
    Task<bool> SetHandledAsync(string alias, string messageId, bool handled, CancellationToken ct);
    Task<(Guid? Consent, bool NeedsSnapshot)> SyncConsentAsync(string alias, Guid grant, CancellationToken ct);
    Task<string?> GetCursorAsync(string alias, CancellationToken ct);
    Task<InboxApplyResult> ApplyAsync(string alias, InboxSyncBatch batch, InboxWriteFence fence, CancellationToken ct);
    Task<bool> RecordFailureAsync(string alias, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct, bool onlyIfCancelRequested = false);
}

/// <summary>A saved cursor for a particular watch, or null when the next sync takes a snapshot.</summary>
public sealed record WatchedFolderCursor(string FolderId, Guid WatchId, string? Cursor);

/// <summary>Changes read from one folder in one sync, applied atomically.</summary>
public sealed record MailFolderSyncBatch(
    IReadOnlyCollection<MailFolderMessage> Upserts, IReadOnlyCollection<string> Removed, bool IsFullSnapshot, string Cursor,
    bool CursorReset)
{
    public IReadOnlySet<string> RemovedFromAllFolders { get; init; } = new HashSet<string>();
}

/// <param name="Unwatched">The folder was unwatched before the changes were saved, so nothing was saved.</param>
/// <param name="Moved">Rows removed from other watched folders because the message left them.</param>
public sealed record MailFolderApplyResult(InboxWriteResult Result, bool Unwatched = false, int Added = 0, int Updated = 0,
    int Removed = 0, int Moved = 0);

/// <summary>Folder selection and sync persistence for the current owner, including the separate Sent copy.</summary>
public interface IMailFolderStore
{
    Task<IReadOnlyList<WatchedMailFolder>> GetWatchedAsync(string alias, CancellationToken ct);
    Task<IReadOnlyList<WatchedFolderCursor>> GetCursorsAsync(string alias, CancellationToken ct);
    Task<bool> WatchAsync(string alias, MailFolder folder, CancellationToken ct);
    Task<bool> UnwatchAsync(string alias, string folderId, CancellationToken ct);
    Task<MailFolderApplyResult> ApplyAsync(string alias, string folderId, Guid watchId, MailFolderSyncBatch batch,
        InboxWriteFence fence, CancellationToken ct);
    Task<InboxWriteResult> CompleteHandoffsAsync(string alias, InboxWriteFence fence, CancellationToken ct);
    Task<bool> RecordFailureAsync(string alias, string folderId, Guid watchId, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct);
    Task<string?> GetSentCursorAsync(string alias, string folderId, CancellationToken ct);
    Task<InboxWriteResult> ApplySentAsync(string alias, string folderId, MailFolderSyncBatch batch, InboxWriteFence fence,
        CancellationToken ct);
    Task<bool> RecordSentFailureAsync(string alias, string folderId, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct);
}
