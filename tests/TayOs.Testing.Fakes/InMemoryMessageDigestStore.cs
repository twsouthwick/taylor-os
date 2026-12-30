using TayOs.Mail;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>One owner's saved digest; real lease and grant checks are exercised against PostgreSQL.</summary>
public sealed class InMemoryMessageDigestStore(Guid owner) : IMessageDigestStore
{
    private MessageDigest? _digest;
    private readonly Dictionary<string, ActionItemState> _marks = new(StringComparer.Ordinal);

    public MessageProcessingLease? LastLease { get; private set; }

    public Task<MessageDigest?> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_digest);
    }

    public Task SaveAsync(MessageProcessingLease lease, MessageDigest digest, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (lease.OwnerId != owner)
            throw new InvalidOperationException("The job belongs to another owner.");

        LastLease = lease;
        _digest = digest;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, ActionItemState>> ReadActionItemStatesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyDictionary<string, ActionItemState>>(new Dictionary<string, ActionItemState>(_marks));
    }

    public Task<bool> SetActionItemStateAsync(string itemKey, ActionItemState state, DateTimeOffset at, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_digest?.ActionItems.Any(item => item.Key == itemKey) != true)
            return Task.FromResult(false);
        if (state == ActionItemState.Open)
            _marks.Remove(itemKey);
        else
            _marks[itemKey] = state;
        return Task.FromResult(true);
    }
}
