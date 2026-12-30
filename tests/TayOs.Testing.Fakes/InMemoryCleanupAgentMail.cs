using System.Net.Mail;
using TayOs.Mail;

namespace TayOs.Testing.Fakes;

/// <summary>
/// The eligible mail one owner's agentic cleanup tools read, for testing a turn's decisions. Add only messages a plan may
/// include; eligibility itself is the real store's query. Similar results are scripted per message.
/// </summary>
public sealed class InMemoryCleanupAgentMail : ICleanupAgentMail
{
    private readonly List<CleanupAgentMessage> _messages = [];
    private readonly Dictionary<string, IReadOnlyList<CleanupAgentMessage>> _similar = new(StringComparer.Ordinal);
    private readonly List<string> _aliases = [];
    private readonly Lock _gate = new();

    /// <summary>The mailbox each read was scoped to, in order.</summary>
    public IReadOnlyList<string> Aliases
    {
        get
        {
            lock (_gate)
                return _aliases.ToArray();
        }
    }

    public void Add(params CleanupAgentMessage[] messages)
    {
        lock (_gate)
            _messages.AddRange(messages);
    }

    /// <summary>Scripts the messages <see cref="FindSimilarAsync"/> returns for <paramref name="messageId"/>.</summary>
    public void SetSimilar(string messageId, params CleanupAgentMessage[] similar)
    {
        lock (_gate)
            _similar[messageId] = similar;
    }

    public Task<IReadOnlyList<CleanupAgentSender>> ListSendersAsync(string alias, SemanticCleanupOptions? semantic, int limit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _aliases.Add(alias);
            return Task.FromResult<IReadOnlyList<CleanupAgentSender>>(_messages
                .GroupBy(m => SenderKey(m.Sender), StringComparer.Ordinal)
                .Select(g => new CleanupAgentSender(g.Key, g.First().Sender, g.Count(),
                    g.OrderByDescending(m => m.ReceivedAtUtc).First().Subject, g.Min(m => m.ReceivedAtUtc), g.Max(m => m.ReceivedAtUtc)))
                .OrderByDescending(s => s.Count).ThenBy(s => s.SenderKey, StringComparer.Ordinal).Take(limit).ToList());
        }
    }

    public Task<CleanupAgentPage> ListGroupAsync(string alias, SemanticCleanupOptions? semantic, CleanupAgentFilter filter,
        int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _aliases.Add(alias);
            IEnumerable<CleanupAgentMessage> messages = _messages;
            if (filter.Sender?.Trim().ToLowerInvariant() is { Length: > 0 } sender)
                messages = messages.Where(m => sender.StartsWith('@')
                    ? SenderKey(m.Sender).EndsWith(sender, StringComparison.Ordinal)
                    : SenderKey(m.Sender) == sender);
            if (filter.SubjectContains?.Trim() is { Length: > 0 } subject)
                messages = messages.Where(m => m.Subject.Contains(subject, StringComparison.OrdinalIgnoreCase));
            if (filter.ReceivedBefore is { } before)
                messages = messages.Where(m => m.ReceivedAtUtc < before);
            var matched = messages.OrderBy(m => m.ReceivedAtUtc).ThenBy(m => m.MessageId, StringComparer.Ordinal).ToList();
            return Task.FromResult(new CleanupAgentPage(matched.Count, matched.Take(limit).ToList()));
        }
    }

    public Task<IReadOnlyList<CleanupAgentMessage>> FindSimilarAsync(string alias, SemanticCleanupOptions? semantic,
        string messageId, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _aliases.Add(alias);
            return Task.FromResult<IReadOnlyList<CleanupAgentMessage>>(
                _similar.TryGetValue(messageId, out var similar) ? similar.Take(limit).ToList() : []);
        }
    }

    private static string SenderKey(string sender) =>
        MailAddress.TryCreate(sender, out var address) ? address.Address.ToLowerInvariant() : sender.Trim().ToLowerInvariant();
}
