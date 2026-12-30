using TayOs.Mail;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's synced messages and saved bodies, for testing what sync reads and records. Pending messages are the newest
/// synced ones without any saved read; a failed read stays out of the pending list until <see cref="MakeDue"/> marks it due,
/// which stands in for the store's retry timing. Set <see cref="CheckFence"/> to refuse reads and saves, as a reconnect, a
/// cancel or a lost lease would. Purging and owner scoping stay on PostgreSQL.
/// </summary>
public sealed class InMemoryMessageBodies : IMessageBodyStore
{
    private readonly Dictionary<(string Alias, string Id), DateTimeOffset> _synced = [];
    private readonly Dictionary<(string Alias, string Id), SavedBody> _bodies = [];
    private readonly HashSet<(string Alias, string Id)> _due = [];
    private readonly Lock _gate = new();

    public Func<InboxWriteFence, InboxWriteResult> CheckFence { get; set; } = _ => InboxWriteResult.Saved;

    /// <summary>Adds synced messages, as an Inbox, folder or Sent sync would.</summary>
    public void Sync(string alias, params (string Id, DateTimeOffset ReceivedAt)[] messages)
    {
        lock (_gate)
            foreach (var (id, receivedAt) in messages)
                _synced[(alias, id)] = receivedAt;
    }

    /// <summary>Makes a failed read pending again.</summary>
    public void MakeDue(string alias, string messageId)
    {
        lock (_gate)
            _due.Add((alias, messageId));
    }

    /// <summary>The saved reads on <paramref name="alias"/> by message id.</summary>
    public IReadOnlyDictionary<string, SavedBody> Bodies(string alias)
    {
        lock (_gate)
            return _bodies.Where(pair => pair.Key.Alias == alias).ToDictionary(pair => pair.Key.Id, pair => pair.Value, StringComparer.Ordinal);
    }

    public Task<IReadOnlyList<string>> ListPendingAsync(string alias, int max, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<string>>([.. _synced
                .Where(pair => pair.Key.Alias == alias && (!_bodies.ContainsKey(pair.Key) || _due.Contains(pair.Key)))
                .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key.Id, StringComparer.Ordinal)
                .Select(pair => pair.Key.Id).Take(max)]);
    }

    public Task CheckAsync(string alias, InboxWriteFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = CheckFence(fence);
        return result == InboxWriteResult.Saved ? Task.CompletedTask : throw new MessageBodyFenceException(result);
    }

    public Task<InboxWriteResult> SaveAsync(string alias, IReadOnlyList<MessageBodyRead> reads, InboxWriteFence fence,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (reads.Count == 0)
            return Task.FromResult(InboxWriteResult.Saved);
        var result = CheckFence(fence);
        if (result != InboxWriteResult.Saved)
            return Task.FromResult(result);
        lock (_gate)
        {
            foreach (var read in reads.Where(read => _synced.ContainsKey((alias, read.MessageId))))
            {
                var key = (alias, read.MessageId);
                _due.Remove(key);
                var existing = _bodies.GetValueOrDefault(key);
                if (existing?.Status == MessageBodyStatus.Saved && read.Status != MessageBodyStatus.Saved)
                    continue;
                _bodies[key] = read.Status == MessageBodyStatus.Saved
                    ? new(read.Status, read.Text ?? "", 0)
                    : new(read.Status, null, (existing?.Attempts ?? 0) + 1);
            }
        }
        return Task.FromResult(InboxWriteResult.Saved);
    }

    public sealed record SavedBody(MessageBodyStatus Status, string? Text, int Attempts);
}
