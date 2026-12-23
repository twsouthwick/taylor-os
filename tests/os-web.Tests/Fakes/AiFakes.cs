using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using TayOs.Services;

namespace TayOs.Tests.Fakes;

/// <summary>
/// Serves owner-keyed synthetic mail to Copilot jobs from <see cref="FakeMailProvider"/>, the same fake the
/// connected-account tests use. Each owner gets its own fake mailbox; reads are recorded to prove owner scoping.
/// </summary>
internal sealed class FakeMailContentSource(Guid ownerId) : IMailContentSource
{
    private readonly Dictionary<Guid, ProviderAccountKey> _mailboxes = [];

    public FakeMailProvider Provider { get; } = new();

    public List<(Guid OwnerId, string? Alias, int Max)> Reads { get; } = [];

    public FakeMailContentSource Add(Guid ownerId, params MailContent[] messages)
    {
        _mailboxes.Add(ownerId, Provider.Seed(ownerId, $"synthetic-{ownerId:N}", "Synthetic mailbox",
            [.. messages.Select(message => new EmailMessage(message.Id, message.Subject, "Inbox", message.From, message.Body))]));
        return this;
    }

    public void SetFailure(Guid ownerId, AccountProviderFailure? failure) => Provider.SetFailure(_mailboxes[ownerId], failure);

    public async Task<IReadOnlyList<MailContent>> ReadMessagesAsync(string? connectionAlias, int maxMessages,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads.Add((ownerId, connectionAlias, maxMessages));
        if (!_mailboxes.TryGetValue(ownerId, out var mailbox))
        {
            return [];
        }

        var messages = await Provider.ListMessagesAsync(mailbox, cancellationToken);
        return [.. messages.Take(maxMessages).Select(message => new MailContent(message.Id, message.From, message.Subject, message.Body))];
    }

    public List<(Guid OwnerId, string Alias, string MessageId)> SingleReads { get; } = [];

    public List<(Guid OwnerId, string Alias, string MessageId, int Max)> ThreadReads { get; } = [];

    private readonly Dictionary<string, string> _threads = new(StringComparer.Ordinal);

    /// <summary>Puts the given synthetic messages in one thread; other messages are their own thread.</summary>
    public FakeMailContentSource Thread(string threadId, params string[] messageIds)
    {
        foreach (var id in messageIds)
        {
            _threads[id] = threadId;
        }

        return this;
    }

    /// <summary>Only reads the thread from the given owner's own fake mailbox, like the owner-scoped Inbox store.</summary>
    public async Task<IReadOnlyList<MailContent>?> ReadThreadAsync(string connectionAlias, string messageId,
        int maxMessages, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThreadReads.Add((ownerId, connectionAlias, messageId, maxMessages));
        if (!_mailboxes.TryGetValue(ownerId, out var mailbox))
        {
            return null;
        }

        var messages = await Provider.ListMessagesAsync(mailbox, cancellationToken);
        if (messages.All(message => message.Id != messageId))
        {
            return null;
        }

        var thread = _threads.GetValueOrDefault(messageId);
        return [.. messages.Where(message => message.Id == messageId || (thread is not null && _threads.GetValueOrDefault(message.Id) == thread))
            .TakeLast(maxMessages).Select(message => new MailContent(message.Id, message.From, message.Subject, message.Body))];
    }

    /// <summary>Only finds the message in the given owner's own fake mailbox, like the owner-scoped Inbox store.</summary>
    public async Task<MailContent?> ReadMessageAsync(string connectionAlias, string messageId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SingleReads.Add((ownerId, connectionAlias, messageId));
        if (!_mailboxes.TryGetValue(ownerId, out var mailbox))
        {
            return null;
        }

        var messages = await Provider.ListMessagesAsync(mailbox, cancellationToken);
        return messages.Where(message => message.Id == messageId)
            .Select(message => new MailContent(message.Id, message.From, message.Subject, message.Body)).SingleOrDefault();
    }
}
