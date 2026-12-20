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
    IReadOnlyList<InboxMessage> Upserts, IReadOnlyList<string> Removed, string NextCursor, bool HasMore, bool IsFullSnapshot);

/// <summary>One message of a conversation read for Inbox triage. Untrusted provider text.</summary>
public sealed record ConversationMessage(string Id, DateTimeOffset Sent, string From, string Subject, string Body);

/// <summary>One Inbox message of a triage thread, at the version and fingerprint triage last saw.</summary>
public sealed record TriageTarget(string Id, int Version, string? Fingerprint);

/// <summary>An Inbox conversation to triage, by its provider conversation ID and its Inbox messages.</summary>
public sealed record TriageThread(string Key, string? ConversationId, TriageTarget[] Targets);

/// <summary>The provider's answer to one cleanup move.</summary>
public enum CleanupWriteResult { Moved, NotFound, NotInInbox, ReconnectRequired, Throttled, Failed, Unknown }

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
}
