using System.Buffers.Text;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;

namespace TayOs.Mail;

/// <summary>
/// Exposes the owner's synced mail threads through <see cref="IMessageThreadSource"/>: the Inbox, watched folders and Sent. It
/// reads only what sync already saved (subjects, senders, bounded previews and, for one thread, saved bodies) through the owner-
/// and connection-scoped Inbox store, and never contacts or writes to a provider. Threads keep the Copilot thread summary's shape
/// (<see cref="IMailContentSource.ReadThreadAsync"/>): the latest <see cref="MessageThreadLimits.MaxMessages"/> synced
/// messages that share a provider thread id, oldest first.
/// </summary>
internal sealed class InboxMessageThreadSource(IInboxThreadIndex index, ICurrentUser currentUser, TimeProvider time,
    MailPlatform platform) : IMessageThreadSource
{
    private const string KeyPrefix = "mail";
    private const int MaxKeyLength = 256;
    private static readonly TimeSpan MinActiveWithin = TimeSpan.FromMinutes(1);

    public async Task<MessageThreadList> ListRecentThreadsAsync(MessageThreadQuery query,
        CancellationToken cancellationToken)
    {
        var window = (query.ActiveWithin ?? MessageThreadLimits.DefaultActiveWithin) switch
        {
            var w when w < MinActiveWithin => MinActiveWithin,
            var w when w > MessageThreadLimits.MaxActiveWithin => MessageThreadLimits.MaxActiveWithin,
            var w => w
        };
        var maxThreads = query.MaxThreads is { } max ? Math.Clamp(max, 1, MessageThreadLimits.MaxThreads) : int.MaxValue;
        var since = time.GetUtcNow() - window;

        var connections = await ReadConnectionsAsync(cancellationToken);
        var messages = await index.ListThreadMessagesAsync(null, since, cancellationToken);
        var heads = Group(currentUser.User.Id, messages.Where(m => connections.ContainsKey(m.MailboxAlias)))
            .Where(h => h.LatestActivity >= since)
            .OrderByDescending(h => h.NeedsYou).ThenByDescending(h => h.LatestActivity).ThenBy(h => h.Key, StringComparer.Ordinal)
            .Take(maxThreads)
            .ToList();
        var threads = await ReadAsync(heads, connections, includeBodies: false, cancellationToken);
        return new MessageThreadList(threads, connections.Values.ToList());
    }

    public async Task<MessageThread?> ReadThreadAsync(string threadKey, CancellationToken cancellationToken)
    {
        if (!TryParseKey(threadKey, out var alias))
        {
            return null;
        }

        // The connection lookup is owner-scoped, so another owner's alias is never found.
        var connections = await ReadConnectionsAsync(cancellationToken);
        if (!connections.ContainsKey(alias))
        {
            return null;
        }

        // The key hashes the owner and connection, so a key from either never matches here.
        var head = Group(currentUser.User.Id, await index.ListThreadMessagesAsync(alias, null, cancellationToken))
            .FirstOrDefault(h => string.Equals(h.Key, threadKey, StringComparison.Ordinal));
        return head is null ? null : (await ReadAsync([head], connections, includeBodies: true, cancellationToken)).SingleOrDefault();
    }

    private async Task<Dictionary<string, MessageConnection>> ReadConnectionsAsync(CancellationToken cancellationToken)
    {
        var connections = new Dictionary<string, MessageConnection>(StringComparer.Ordinal);
        foreach (var connection in await index.ListThreadConnectionsAsync(cancellationToken))
        {
            if (platform.AccountMetadata<MailThreadSource>(connection.Provider) is { } source)
            {
                connections[connection.Alias] = new MessageConnection(connection.Alias, source.Kind,
                    !connection.IsConnected ? MessageConnectionState.Disconnected
                    : connection.NeedsReconnect ? MessageConnectionState.NeedsReconnect
                    : MessageConnectionState.Connected, connection.DisplayName ?? "Connected account", connection.LastSyncedAtUtc);
            }
        }
        return connections;
    }

    /// <summary>
    /// Reads every selected thread's previews in one query, keeping the threads' order. Bodies are read only with
    /// <paramref name="includeBodies"/>, for a single thread.
    /// </summary>
    private async Task<List<MessageThread>> ReadAsync(IReadOnlyList<ThreadHead> heads,
        IReadOnlyDictionary<string, MessageConnection> connections, bool includeBodies, CancellationToken cancellationToken)
    {
        var wanted = heads.SelectMany(h => h.Messages.Select(m => (h.Alias, m.MessageId))).ToList();
        var previews = (await index.ReadPreviewsAsync(wanted, cancellationToken))
            .ToDictionary(p => (p.MailboxAlias, p.MessageId), p => p.Preview);
        var bodies = includeBodies
            ? (await index.ReadBodiesAsync(wanted, cancellationToken)).ToDictionary(b => (b.MailboxAlias, b.MessageId))
            : null;

        List<MessageThread> threads = [];
        foreach (var head in heads)
        {
            // A message removed by a sync since the facts were read is left out.
            var messages = head.Messages.Where(m => previews.ContainsKey((head.Alias, m.MessageId)))
                .Select(m =>
                {
                    var message = new ThreadMessage(Participant(m.Sender), m.ReceivedAtUtc,
                        InboxText.Clean(previews[(head.Alias, m.MessageId)], MessageThreadLimits.MaxTextLength)) { IsFromOwner = m.IsSent };
                    return bodies?.GetValueOrDefault((head.Alias, m.MessageId)) is not { } body ? message
                        : message with { BodyState = body.State, Body = body.Text, BodyTruncated = body.Truncated };
                })
                .ToList();
            if (messages.Count == 0)
            {
                continue;
            }
            var participants = messages.Select(m => m.Sender).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)
                .Take(MessageThreadLimits.MaxParticipants).ToList();
            threads.Add(new MessageThread(head.Key, connections[head.Alias],
                InboxText.Clean(head.Subject, MessageThreadLimits.MaxSubjectLength), head.LatestActivity, head.NeedsYou,
                participants, messages));
        }
        return threads;
    }

    /// <summary>A display name only, or the sender's domain when there is none or it is itself an address.</summary>
    internal static string Participant(string from)
    {
        var name = MailAddress.TryCreate(from, out var address)
            ? address.DisplayName is { Length: > 0 } display && !display.Contains('@', StringComparison.Ordinal) ? display : address.Host
            : from.Contains('@', StringComparison.Ordinal) ? "" : from;
        return InboxText.Clean(name, MessageThreadLimits.MaxParticipantLength);
    }

    private static IEnumerable<ThreadHead> Group(Guid ownerId, IEnumerable<InboxThreadMessage> messages) =>
        // A message without a provider thread id is its own thread, as in IMailContentSource.ReadThreadAsync.
        messages.GroupBy(m => (m.MailboxAlias, IsConversation: m.ConversationId is not null, Id: m.ConversationId ?? m.MessageId))
            .Select(group =>
            {
                var latest = group.OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.MessageId, StringComparer.Ordinal)
                    .Take(MessageThreadLimits.MaxMessages).ToList();
                var newest = latest[0];
                latest.Reverse();
                return new ThreadHead(Key(ownerId, group.Key.MailboxAlias, group.Key.IsConversation, group.Key.Id),
                    group.Key.MailboxAlias, newest.Subject, newest.ReceivedAtUtc, group.Any(m => m.NeedsYou), latest);
            });

    /// <summary>
    /// An opaque key bound to the owner and connection. It hashes the provider thread (or message) id, so it is stable
    /// across syncs and never reveals that id.
    /// </summary>
    internal static string Key(Guid ownerId, string alias, bool isConversation, string id)
    {
        var material = $"tayos.thread.v1\n{ownerId:N}\n{alias}\n{(isConversation ? 'c' : 'm')}\n{id}";
        return $"{KeyPrefix}.{alias}.{Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(material)))}";
    }

    internal static bool TryParseKey(string? key, out string alias)
    {
        alias = "";
        var parts = key is { Length: > 0 and <= MaxKeyLength } ? key.Split('.') : [];
        if (parts is not [KeyPrefix, { Length: > 0 } connection, { Length: > 0 }])
        {
            return false;
        }
        alias = connection;
        return true;
    }

    /// <summary>A thread's facts with its latest messages, oldest first.</summary>
    private sealed record ThreadHead(string Key, string Alias, string Subject, DateTimeOffset LatestActivity, bool NeedsYou,
        IReadOnlyList<InboxThreadMessage> Messages);
}