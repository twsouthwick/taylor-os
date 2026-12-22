namespace TayOs.Mail;

// Mail features of a connected account. Each is bound to one owner's account and owns auth through the account's binding.

public sealed record InboxMessage(string Id, string Sender, string Subject, DateTimeOffset ReceivedAt, bool IsRead, string? Preview,
    string? ConversationId = null);

/// <summary>
/// One page of Inbox changes. <see cref="IsFullSnapshot"/> pages list every current message, so
/// messages missing from the whole snapshot were removed. Continue with <see cref="NextCursor"/>
/// while <see cref="HasMore"/> is true; only the cursor of the final page is a resumable cursor.
/// </summary>
public sealed record InboxChanges(
    IReadOnlyList<InboxMessage> Upserts, IReadOnlyList<string> Removed, string NextCursor, bool HasMore, bool IsFullSnapshot)
{
    /// <summary>Messages confirmed deleted or outside every synced folder, such as Gmail Trash and Spam.</summary>
    public IReadOnlyList<string> RemovedFromAllFolders { get; init; } = [];
}

/// <summary>One message of a conversation read for Inbox triage. Untrusted provider text.</summary>
public sealed record ConversationMessage(string Id, DateTimeOffset Sent, string From, string Subject, string Body);

/// <summary>One synced message of a triage thread, at the version and fingerprint triage last saw.</summary>
public sealed record TriageTarget(string Id, int Version, string? Fingerprint)
{
    public string? FolderId { get; init; }
    public string? FolderName { get; init; }
}

/// <summary>A conversation to triage, by its provider conversation ID and its synced messages.</summary>
public sealed record TriageThread(string Key, string? ConversationId, TriageTarget[] Targets);

/// <summary>The provider's answer to one cleanup move.</summary>
public enum CleanupWriteResult { Moved, NotFound, NotInExpectedFolder, ReconnectRequired, Throttled, Failed, Unknown }

/// <summary>
/// Rechecks the caller's grant, lease or attempt before a provider request. It throws when the request must not be sent.
/// </summary>
public delegate Task ProviderRequestCheck(CancellationToken ct);

/// <summary>
/// Reads Inbox changes from a cursor: Graph delta or Gmail history, or a full snapshot without one. It only issues provider
/// reads. A rejected token is refreshed once and the page read again.
/// </summary>
public interface IInboxChangesFeature
{
    Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct);
}

/// <summary>Reads a whole conversation for Inbox triage with read-only requests.</summary>
public interface IConversationFeature
{
    /// <summary>
    /// Reads <paramref name="thread"/>'s conversation. <paramref name="authorize"/> runs before and after each access token is
    /// obtained, so the caller can recheck its attempt before every request. A rejected token is refreshed once, after
    /// <paramref name="authorize"/> runs again, and the conversation read again.
    /// </summary>
    /// <exception cref="Accounts.AccountProviderException">
    /// The provider failed; <see cref="Accounts.AccountProviderFailure.Incomplete"/> when the conversation couldn't be read in full.
    /// </exception>
    Task<IReadOnlyList<ConversationMessage>> ReadAsync(TriageThread thread, ProviderRequestCheck authorize, CancellationToken ct);
}

/// <summary>
/// Reads one message's text body with read-only requests. Only that message is read: not its conversation, attachments or
/// remote content. HTML bodies are converted to plain text.
/// </summary>
public interface IMessageBodyFeature
{
    /// <summary>
    /// Reads <paramref name="messageId"/>, a provider message ID from Inbox sync. <paramref name="authorize"/> runs before and
    /// after each access token is obtained. A rejected token is refreshed once, after <paramref name="authorize"/> runs again.
    /// </summary>
    /// <exception cref="Accounts.AccountProviderException">
    /// The provider failed; <see cref="Accounts.AccountProviderFailure.Incomplete"/> when the message couldn't be read in full.
    /// </exception>
    Task<ConversationMessage> ReadBodyAsync(string messageId, ProviderRequestCheck authorize, CancellationToken ct);
}

/// <summary>The outcome of reading one message's raw MIME content.</summary>
public enum RawMessageStatus { Read, NotFound, TooLarge }

/// <summary>
/// One message's raw MIME bytes, or why they weren't read. The content is untrusted provider data; keep it only as long as the
/// caller needs it and never log it.
/// </summary>
public sealed class RawMessage
{
    private RawMessage(RawMessageStatus status, ReadOnlyMemory<byte> content) => (Status, Content) = (status, content);

    public RawMessageStatus Status { get; }

    /// <summary>The MIME bytes when <see cref="Status"/> is <see cref="RawMessageStatus.Read"/>, otherwise empty.</summary>
    public ReadOnlyMemory<byte> Content { get; }

    public static RawMessage NotFound { get; } = new(RawMessageStatus.NotFound, default);
    public static RawMessage TooLarge { get; } = new(RawMessageStatus.TooLarge, default);
    public static RawMessage Read(ReadOnlyMemory<byte> content) => new(RawMessageStatus.Read, content);

    public override string ToString() => $"{nameof(RawMessage)} {{ {Status} }}";
}

/// <summary>Reads one message's raw MIME content with a read-only request, for checks such as DKIM verification.</summary>
public interface IRawMessageFeature
{
    /// <summary>
    /// Reads <paramref name="messageId"/>, a provider message ID from Inbox sync, as MIME bytes. Messages larger than
    /// <paramref name="maxBytes"/> return <see cref="RawMessage.TooLarge"/> without being read in full.
    /// <paramref name="authorize"/> runs before and after each access token is obtained, so the caller can recheck its grant
    /// before every request. A rejected token is refreshed once, after <paramref name="authorize"/> runs again, and the message
    /// read again.
    /// </summary>
    /// <exception cref="Accounts.AccountProviderException">The provider failed or the account needs to be reconnected.</exception>
    Task<RawMessage> ReadAsync(string messageId, int maxBytes, ProviderRequestCheck authorize, CancellationToken ct);
}

/// <summary>Links to one message in the provider's web mail. Bound only where the provider has a stable link.</summary>
public interface IMessageLinkFeature
{
    /// <summary>The web mail address for <paramref name="messageId"/>, a provider message ID from Inbox sync.</summary>
    string WebLink(string messageId);
}

/// <summary>
/// Moves one confirmed message for cleanup. Bound only when the owner enabled cleanup; the cleanup commit still checks the
/// grant revision and cleanup setting.
/// </summary>
public interface IMailMoveFeature
{
    /// <summary>
    /// Sends the move. <paramref name="authorize"/> runs after the access token is obtained or renewed and just before each
    /// send, with <c>true</c> for the retry, so the caller can recheck the grant, lease and message; a token renewal can
    /// outlast a reconnect or a change to cleanup. A rejected token is refreshed and the move sent once more; other results,
    /// including <see cref="CleanupWriteResult.Unknown"/>, are never retried.
    /// </summary>
    /// <returns>The provider's result, or null when <paramref name="authorize"/> declined and nothing was sent.</returns>
    Task<CleanupWriteResult?> MoveAsync(string messageId, string destinationId, Func<bool, CancellationToken, Task<bool>> authorize,
        CancellationToken ct);

    /// <summary>Moves from the expected provider folder or label. Null specifies the Inbox.</summary>
    Task<CleanupWriteResult?> MoveAsync(string messageId, string? sourceFolderId, string destinationId,
        Func<bool, CancellationToken, Task<bool>> authorize, CancellationToken ct) =>
        sourceFolderId is null ? MoveAsync(messageId, destinationId, authorize, ct) : Task.FromResult<CleanupWriteResult?>(CleanupWriteResult.Failed);
}
