using System.Buffers.Text;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;

namespace TayOs.Services;

/// <summary>
/// Exposes the owner's synced Outlook and Gmail Inbox threads through <see cref="IMessageThreadSource"/>. It reads only
/// what Inbox sync already saved (subjects, senders and bounded previews) through the owner- and connection-scoped
/// stores, and never contacts or writes to a provider.
/// </summary>
internal sealed class InboxMessageThreadSource(IInboxThreadIndex index, IMailContentSource mail, TimeProvider time)
    : IMessageThreadSource
{
    private const string KeyPrefix = "mail";
    private const int MaxKeyLength = 256;
    private static readonly TimeSpan MinActiveWithin = TimeSpan.FromMinutes(1);

    public async Task<MessageThreadList> ListRecentThreadsAsync(Guid ownerId, MessageThreadQuery query,
        CancellationToken cancellationToken)
    {
        var window = (query.ActiveWithin ?? MessageThreadLimits.DefaultActiveWithin) switch
        {
            var w when w < MinActiveWithin => MinActiveWithin,
            var w when w > MessageThreadLimits.MaxActiveWithin => MessageThreadLimits.MaxActiveWithin,
            var w => w
        };
        var maxThreads = Math.Clamp(query.MaxThreads, 1, MessageThreadLimits.MaxThreads);
        var since = time.GetUtcNow() - window;

        var connections = await ReadConnectionsAsync(ownerId, cancellationToken);
        var messages = await index.ListThreadMessagesAsync(ownerId, null, since, cancellationToken);
        var heads = Group(ownerId, messages.Where(m => connections.ContainsKey(m.MailboxAlias)))
            .Where(h => h.LatestActivity >= since)
            .OrderByDescending(h => h.NeedsYou).ThenByDescending(h => h.LatestActivity).ThenBy(h => h.Key, StringComparer.Ordinal)
            .Take(maxThreads)
            .ToList();

        List<MessageThread> threads = [];
        foreach (var head in heads)
        {
            if (await ReadAsync(ownerId, head, connections[head.Alias], cancellationToken) is { } thread)
            {
                threads.Add(thread);
            }
        }
        return new MessageThreadList(threads, connections.Values.ToList());
    }

    public async Task<MessageThread?> ReadThreadAsync(Guid ownerId, string threadKey, CancellationToken cancellationToken)
    {
        if (!TryParseKey(threadKey, out var alias))
        {
            return null;
        }

        // The connection lookup is owner-scoped, so another owner's alias is never found.
        var connections = await ReadConnectionsAsync(ownerId, cancellationToken);
        if (!connections.TryGetValue(alias, out var connection))
        {
            return null;
        }

        // The key hashes the owner and connection, so a key from either never matches here.
        var head = Group(ownerId, await index.ListThreadMessagesAsync(ownerId, alias, null, cancellationToken))
            .FirstOrDefault(h => string.Equals(h.Key, threadKey, StringComparison.Ordinal));
        return head is null ? null : await ReadAsync(ownerId, head, connection, cancellationToken);
    }

    private async Task<Dictionary<string, MessageConnection>> ReadConnectionsAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var connections = new Dictionary<string, MessageConnection>(StringComparer.Ordinal);
        foreach (var connection in await index.ListThreadConnectionsAsync(ownerId, cancellationToken))
        {
            if (SourceKind(connection.Provider) is { } source)
            {
                connections[connection.Alias] = new MessageConnection(connection.Alias, source,
                    !connection.IsConnected ? MessageConnectionState.Disconnected
                    : connection.NeedsReconnect ? MessageConnectionState.NeedsReconnect
                    : MessageConnectionState.Connected);
            }
        }
        return connections;
    }

    // Only Inbox-synced providers have threads; other local mailboxes never sync and are skipped.
    private static MessageSourceKind? SourceKind(string provider) => provider switch
    {
        "graph" => MessageSourceKind.Outlook,
        "google" => MessageSourceKind.Gmail,
        _ => null
    };

    private async Task<MessageThread?> ReadAsync(Guid ownerId, ThreadHead head, MessageConnection connection,
        CancellationToken cancellationToken)
    {
        // Reuses the Copilot mail read: owner- and connection-scoped, latest messages only, oldest first.
        var content = await mail.ReadThreadAsync(ownerId, head.Alias, head.LatestMessageId, MessageThreadLimits.MaxMessages,
            cancellationToken);
        if (content is null or { Count: 0 })
        {
            return null;
        }

        var messages = content.TakeLast(MessageThreadLimits.MaxMessages)
            .Select(m => new ThreadMessage(Participant(m.From), m.ReceivedAt ?? head.LatestActivity,
                InboxText.Clean(m.Body, MessageThreadLimits.MaxTextLength)))
            .ToList();
        var participants = messages.Select(m => m.Sender).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)
            .Take(MessageThreadLimits.MaxParticipants).ToList();
        return new MessageThread(head.Key, connection, InboxText.Clean(head.Subject, MessageThreadLimits.MaxSubjectLength),
            head.LatestActivity, head.NeedsYou, participants, messages);
    }

    /// <summary>A display name only, or the sender's domain when there is none. Never a full address.</summary>
    internal static string Participant(string from)
    {
        var name = MailAddress.TryCreate(from, out var address)
            ? address.DisplayName is { Length: > 0 } display ? display : address.Host
            : from.Contains('@', StringComparison.Ordinal) ? "" : from;
        return InboxText.Clean(name, MessageThreadLimits.MaxParticipantLength);
    }

    private static IEnumerable<ThreadHead> Group(Guid ownerId, IEnumerable<InboxThreadMessage> messages) =>
        // A message without a provider thread id is its own thread, as in IMailContentSource.ReadThreadAsync.
        messages.GroupBy(m => (m.MailboxAlias, IsConversation: m.ConversationId is not null, Id: m.ConversationId ?? m.MessageId))
            .Select(group =>
            {
                var latest = group.OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.MessageId, StringComparer.Ordinal).First();
                return new ThreadHead(Key(ownerId, group.Key.MailboxAlias, group.Key.IsConversation, group.Key.Id),
                    group.Key.MailboxAlias, latest.MessageId, latest.Subject, latest.ReceivedAtUtc, group.Any(m => m.NeedsYou));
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

    private sealed record ThreadHead(string Key, string Alias, string LatestMessageId, string Subject,
        DateTimeOffset LatestActivity, bool NeedsYou);
}
