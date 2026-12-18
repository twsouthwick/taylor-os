using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class InboxMessageThreadSourceTests
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = new(Now);
    private readonly FakeInbox _inbox = new();

    private InboxMessageThreadSource Source => new(_inbox, _inbox, _time);

    [Fact]
    public async Task RecentThreadsListNeedsYouFirstThenNewestAndIncludeSingleMessageThreads()
    {
        _inbox.Connect(Alice, "outlook", "graph").Connect(Alice, "gmail", "google");
        _inbox.Add(Alice, "outlook", "conv-plan", "p1", "Plan", hoursAgo: 30)
            .Add(Alice, "outlook", "conv-plan", "p2", "Re: Plan", hoursAgo: 2)
            .Add(Alice, "gmail", null, "solo", "Lunch?", hoursAgo: 1)
            .Add(Alice, "gmail", "conv-bill", "b1", "Invoice", hoursAgo: 48, needsYou: true)
            .Add(Alice, "outlook", "conv-old", "o1", "Old thread", hoursAgo: 8 * 24, needsYou: true)
            // An older message of a recent thread is still part of that thread.
            .Add(Alice, "gmail", "conv-bill", "b0", "Invoice", hoursAgo: 9 * 24);

        var list = await Source.ListRecentThreadsAsync(Alice, new MessageThreadQuery(), default);

        Assert.Equal(["Invoice", "Lunch?", "Re: Plan"], list.Threads.Select(t => t.Subject));
        Assert.Equal([true, false, false], list.Threads.Select(t => t.NeedsYou));
        Assert.Equal([2, 1, 2], list.Threads.Select(t => t.Messages.Count));
        Assert.Equal([MessageSourceKind.Gmail, MessageSourceKind.Gmail, MessageSourceKind.Outlook],
            list.Threads.Select(t => t.Connection.Source));
        Assert.Equal(Now.AddHours(-2), list.Threads[2].LatestActivity);
        Assert.Equal(["Plan", "Re: Plan"], list.Threads[2].Messages.Select(m => m.Text));

        var limited = await Source.ListRecentThreadsAsync(Alice, new MessageThreadQuery(TimeSpan.FromHours(3), MaxThreads: 1), default);
        Assert.Equal(["Lunch?"], limited.Threads.Select(t => t.Subject));
    }

    [Fact]
    public async Task ThreadKeysAreOpaqueStableAndOwnerAndConnectionScoped()
    {
        _inbox.Connect(Alice, "outlook", "graph").Connect(Alice, "gmail", "google").Connect(Bob, "bob-mail", "graph");
        _inbox.Add(Alice, "outlook", "provider-thread-0001", "provider-message-0001", "Alice thread", hoursAgo: 1)
            .Add(Alice, "gmail", "provider-thread-0001", "provider-message-0002", "Alice Gmail thread", hoursAgo: 2)
            .Add(Bob, "bob-mail", "provider-thread-0001", "provider-message-0001", "Bob thread", hoursAgo: 1);

        var alice = (await Source.ListRecentThreadsAsync(Alice, new MessageThreadQuery(), default)).Threads;
        var bob = Assert.Single((await Source.ListRecentThreadsAsync(Bob, new MessageThreadQuery(), default)).Threads);
        var outlookKey = alice.Single(t => t.Connection.Alias == "outlook").Key;
        var gmailKey = alice.Single(t => t.Connection.Alias == "gmail").Key;

        Assert.All(alice.Select(t => t.Key).Append(bob.Key), key =>
        {
            Assert.DoesNotContain("provider-", key);
        });
        Assert.NotEqual(outlookKey, gmailKey);

        // A later sync with new messages and content keeps the key.
        _inbox.Add(Alice, "outlook", "provider-thread-0001", "provider-message-0003", "Re: Alice thread", hoursAgo: 0);
        var reread = Assert.IsType<MessageThread>(await Source.ReadThreadAsync(Alice, outlookKey, default));
        Assert.Equal((outlookKey, "Re: Alice thread", 2), (reread.Key, reread.Subject, reread.Messages.Count));

        Assert.Null(await Source.ReadThreadAsync(Bob, outlookKey, default));
        Assert.Null(await Source.ReadThreadAsync(Alice, bob.Key, default));
        Assert.Null(await Source.ReadThreadAsync(Alice, outlookKey.Replace("mail.outlook.", "mail.gmail.", StringComparison.Ordinal), default));
        Assert.Null(await Source.ReadThreadAsync(Alice, "mail.outlook.not-a-key", default));
        Assert.Null(await Source.ReadThreadAsync(Alice, "provider-thread-0001", default));
        Assert.Null(await Source.ReadThreadAsync(Alice, "", default));
    }

    [Fact]
    public async Task ALongThreadKeepsItsLatestMessagesOldestFirstWithBoundedText()
    {
        _inbox.Connect(Alice, "outlook", "graph");
        for (var i = 1; i <= 25; i++)
        {
            _inbox.Add(Alice, "outlook", "conv", $"m{i:00}", new string('s', 500), hoursAgo: 30 - i, body: $"#{i:00} " + new string('b', 5000));
        }

        var thread = Assert.Single((await Source.ListRecentThreadsAsync(Alice, new MessageThreadQuery(), default)).Threads);

        Assert.Equal(MessageThreadLimits.MaxMessages, thread.Messages.Count);
        Assert.StartsWith("#06 ", thread.Messages[0].Text);
        Assert.StartsWith("#25 ", thread.Messages[^1].Text);
        Assert.Equal(thread.Messages.Select(m => m.SentAt).Order(), thread.Messages.Select(m => m.SentAt));
        Assert.All(thread.Messages, m => Assert.Equal(MessageThreadLimits.MaxTextLength, m.Text.Length));
        Assert.Equal(MessageThreadLimits.MaxSubjectLength, thread.Subject.Length);
        Assert.All(_inbox.ThreadReads, max => Assert.Equal(MessageThreadLimits.MaxMessages, max));
    }

    [Fact]
    public async Task ParticipantsAreMinimizedToNamesOrDomains()
    {
        _inbox.Connect(Alice, "gmail", "google");
        _inbox.Add(Alice, "gmail", "conv", "a", "Hi", hoursAgo: 3, from: "Ana Smith <ana@example.test>")
            .Add(Alice, "gmail", "conv", "b", "Re: Hi", hoursAgo: 2, from: "bob@corp.example")
            .Add(Alice, "gmail", "conv", "c", "Re: Hi", hoursAgo: 1, from: "Ana Smith <ana@example.test>");

        var thread = Assert.Single((await Source.ListRecentThreadsAsync(Alice, new MessageThreadQuery(), default)).Threads);

        Assert.Equal(["Ana Smith", "corp.example"], thread.Participants);
        Assert.Equal(["Ana Smith", "corp.example", "Ana Smith"], thread.Messages.Select(m => m.Sender));
        Assert.DoesNotContain(thread.Messages, m => m.Sender.Contains('@'));
    }

    [Fact]
    public async Task ThreadsFromAccountsThatNeedReconnectingOrAreDisconnectedKeepThatState()
    {
        _inbox.Connect(Alice, "ok", "graph")
            .Connect(Alice, "stale", "google", needsReconnect: true)
            .Connect(Alice, "gone", "graph", isConnected: false)
            .Connect(Alice, "quiet", "google", needsReconnect: true)
            .Connect(Alice, "local", "personal");
        _inbox.Add(Alice, "ok", "c1", "1", "Fine", hoursAgo: 1)
            .Add(Alice, "stale", "c2", "2", "Stale", hoursAgo: 2)
            .Add(Alice, "gone", "c3", "3", "Gone", hoursAgo: 3)
            .Add(Alice, "local", "c4", "4", "Never synced", hoursAgo: 4);

        var list = await Source.ListRecentThreadsAsync(Alice, new MessageThreadQuery(), default);

        Assert.Equal(
            [("Fine", MessageConnectionState.Connected), ("Stale", MessageConnectionState.NeedsReconnect),
                ("Gone", MessageConnectionState.Disconnected)],
            list.Threads.Select(t => (t.Subject, t.Connection.State)));
        Assert.Equal(MessageConnectionState.NeedsReconnect, list.Connections.Single(c => c.Alias == "quiet").State);
        Assert.DoesNotContain(list.Connections, c => c.Alias == "local");
        Assert.Equal(MessageConnectionState.NeedsReconnect,
            (await Source.ReadThreadAsync(Alice, list.Threads[1].Key, default))!.Connection.State);
    }

    /// <summary>Owner-keyed synthetic Inbox that mirrors <see cref="InboxStore"/>'s scoping and thread reads.</summary>
    private sealed class FakeInbox : IInboxThreadIndex, IMailContentSource
    {
        private readonly List<(Guid Owner, InboxThreadConnection Connection)> _connections = [];
        private readonly List<(Guid Owner, InboxThreadMessage Message, string From, string Body)> _messages = [];

        public List<int> ThreadReads { get; } = [];

        public FakeInbox Connect(Guid owner, string alias, string provider, bool isConnected = true, bool needsReconnect = false)
        {
            _connections.Add((owner, new InboxThreadConnection(alias, provider, isConnected, needsReconnect)));
            return this;
        }

        public FakeInbox Add(Guid owner, string alias, string? conversation, string id, string subject, double hoursAgo,
            bool needsYou = false, string from = "Sender <sender@example.test>", string? body = null)
        {
            _messages.Add((owner, new InboxThreadMessage(alias, conversation, id, subject, Now.AddHours(-hoursAgo), needsYou),
                from, body ?? subject));
            return this;
        }

        public Task<IReadOnlyList<InboxThreadConnection>> ListThreadConnectionsAsync(Guid ownerId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<InboxThreadConnection>>(
                _connections.Where(c => c.Owner == ownerId).Select(c => c.Connection).ToList());

        public Task<IReadOnlyList<InboxThreadMessage>> ListThreadMessagesAsync(Guid ownerId, string? connectionAlias,
            DateTimeOffset? activeSince, CancellationToken ct)
        {
            var owned = Owned(ownerId).Where(m => connectionAlias is null || m.MailboxAlias == connectionAlias).ToList();
            return Task.FromResult<IReadOnlyList<InboxThreadMessage>>(owned.Where(m => activeSince is not { } since
                || (m.ConversationId is null ? m.ReceivedAtUtc >= since
                    : owned.Any(o => o.MailboxAlias == m.MailboxAlias && o.ConversationId == m.ConversationId && o.ReceivedAtUtc >= since)))
                .ToList());
        }

        public Task<IReadOnlyList<MailContent>?> ReadThreadAsync(Guid ownerId, string connectionAlias, string messageId,
            int maxMessages, CancellationToken cancellationToken)
        {
            ThreadReads.Add(maxMessages);
            var owned = _messages.Where(m => m.Owner == ownerId && m.Message.MailboxAlias == connectionAlias).ToList();
            if (owned.FirstOrDefault(m => m.Message.MessageId == messageId) is not { Message: { } selected })
            {
                return Task.FromResult<IReadOnlyList<MailContent>?>(null);
            }
            var thread = owned.Where(m => selected.ConversationId is null
                    ? m.Message.MessageId == messageId : m.Message.ConversationId == selected.ConversationId)
                .OrderByDescending(m => m.Message.ReceivedAtUtc).Take(maxMessages).Reverse()
                .Select(m => new MailContent($"{connectionAlias}:0:{m.Message.MessageId}", m.From, m.Message.Subject, m.Body,
                    m.Message.ReceivedAtUtc))
                .ToList();
            return Task.FromResult<IReadOnlyList<MailContent>?>(thread);
        }

        private IEnumerable<InboxThreadMessage> Owned(Guid ownerId) => _messages.Where(m => m.Owner == ownerId).Select(m => m.Message);

        public Task<IReadOnlyList<MailContent>> ReadMessagesAsync(Guid ownerId, string? connectionAlias, int maxMessages,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<MailContent?> ReadMessageAsync(Guid ownerId, string connectionAlias, string messageId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
