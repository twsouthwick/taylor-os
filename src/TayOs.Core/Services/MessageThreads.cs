namespace TayOs.Services;

/// <summary>The source's display label. Sources can supply new kinds without changing their consumers.</summary>
public sealed record MessageSourceKind(string Label)
{
    public static readonly MessageSourceKind Outlook = new("Outlook");
    public static readonly MessageSourceKind Gmail = new("Gmail");

    public override string ToString() => Label;
}

/// <summary>Whether Taylor OS can still refresh a connection. Its saved threads are reported either way.</summary>
public enum MessageConnectionState { Connected, NeedsReconnect, Disconnected }

/// <summary>
/// One of the owner's connections, identified by its owner-scoped alias (never a provider account ID).
/// The source supplies its display name and the freshness of its saved copy.
/// </summary>
public sealed record MessageConnection(string Alias, MessageSourceKind Source, MessageConnectionState State,
    string DisplayName, DateTimeOffset? LastSyncedAtUtc = null);

/// <summary>One message in a thread. <see cref="Sender"/> is a minimized name and <see cref="Text"/> a bounded preview.</summary>
public sealed record ThreadMessage(string Sender, DateTimeOffset SentAt, string Text);

/// <summary>
/// A source-neutral conversation thread. <see cref="Key"/> is opaque, owner-scoped and stable across syncs, and never
/// contains provider message or thread IDs. Every text field is untrusted provider data.
/// </summary>
/// <param name="NeedsYou">True when an unhandled message in the thread was classified as needing the owner.</param>
/// <param name="Messages">At most <see cref="MessageThreadLimits.MaxMessages"/> of the latest messages, oldest first.</param>
public sealed record MessageThread(
    string Key, MessageConnection Connection, string Subject, DateTimeOffset LatestActivity, bool NeedsYou,
    IReadOnlyList<string> Participants, IReadOnlyList<ThreadMessage> Messages);

/// <summary>
/// Recent threads plus every connection they could come from, so a connection that needs reconnecting is reported even
/// when it has no recent threads.
/// </summary>
public sealed record MessageThreadList(IReadOnlyList<MessageThread> Threads, IReadOnlyList<MessageConnection> Connections);

/// <summary>
/// Which threads to list. Both values are clamped to <see cref="MessageThreadLimits"/>, except that a null
/// <paramref name="MaxThreads"/> lists every thread in the window.
/// </summary>
public sealed record MessageThreadQuery(TimeSpan? ActiveWithin = null, int? MaxThreads = MessageThreadLimits.DefaultMaxThreads);

public static class MessageThreadLimits
{
    public const int MaxMessages = 20;
    public const int MaxTextLength = 1000;
    public const int MaxSubjectLength = 200;
    public const int MaxParticipantLength = 100;
    public const int MaxParticipants = 10;
    public const int DefaultMaxThreads = 50;
    public const int MaxThreads = 100;
    public static readonly TimeSpan DefaultActiveWithin = TimeSpan.FromDays(7);
    public static readonly TimeSpan MaxActiveWithin = TimeSpan.FromDays(30);
}

/// <summary>
/// Reads the owner's conversation threads from data Taylor OS already holds. Implementations scope every read to
/// <c>ownerId</c>, never contact or write to a provider, and treat a key from another owner or connection as not found.
/// </summary>
public interface IMessageThreadSource
{
    /// <summary>
    /// Lists threads with activity inside the query window, including single-message threads. Threads that need the
    /// owner come first, then the most recently active, then by key.
    /// </summary>
    Task<MessageThreadList> ListRecentThreadsAsync(Guid ownerId, MessageThreadQuery query, CancellationToken cancellationToken);

    /// <summary>Reads one thread by its key, or null when the owner has no such thread.</summary>
    Task<MessageThread?> ReadThreadAsync(Guid ownerId, string threadKey, CancellationToken cancellationToken);
}
