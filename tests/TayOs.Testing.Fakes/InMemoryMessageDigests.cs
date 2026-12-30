using TayOs.Mail;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's saved Messages digest and action item marks. Set <see cref="LeaseLost"/> to refuse a save as the store does
/// when the job lost its lease. Hiding threads of narrowed or removed connections is the real store's rule and stays on
/// PostgreSQL.
/// </summary>
public sealed class InMemoryMessageDigests : IMessageDigestStore
{
    private readonly Dictionary<string, ActionItemState> _states = new(StringComparer.Ordinal);
    private readonly List<(MailJobLease Lease, MessageDigest Digest)> _saves = [];
    private readonly Lock _gate = new();
    private MessageDigest? _digest;

    /// <summary>When true, saves throw <see cref="OperationCanceledException"/> and keep the saved digest.</summary>
    public bool LeaseLost { get; set; }

    /// <summary>Every accepted save, in order.</summary>
    public IReadOnlyList<(MailJobLease Lease, MessageDigest Digest)> Saves
    {
        get
        {
            lock (_gate)
                return _saves.ToArray();
        }
    }

    public Task<MessageDigest?> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_digest);
    }

    public Task SaveAsync(MailJobLease lease, MessageDigest digest, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (LeaseLost)
                throw new OperationCanceledException("The digest job lost its lease or was cancelled.");
            _digest = digest with { JobId = lease.JobId };
            _saves.Add((lease, _digest));
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, ActionItemState>> ReadActionItemStatesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyDictionary<string, ActionItemState>>(
                new Dictionary<string, ActionItemState>(_states, StringComparer.Ordinal));
    }

    public Task<bool> SetActionItemStateAsync(string itemKey, ActionItemState state, DateTimeOffset at, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_digest?.ActionItems.Any(item => item.Key == itemKey) != true)
                return Task.FromResult(false);
            if (state == ActionItemState.Open)
                _states.Remove(itemKey);
            else
                _states[itemKey] = state;
            return Task.FromResult(true);
        }
    }
}
