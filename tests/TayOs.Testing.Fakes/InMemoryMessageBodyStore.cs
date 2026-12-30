using TayOs.Mail;

namespace TayOs.Testing.Fakes;

/// <summary>Scripts the due bodies and fence result for one owner; SQL eligibility and retention are not simulated.</summary>
public sealed class InMemoryMessageBodyStore(Guid owner) : IMessageBodyStore
{
    private readonly Dictionary<string, IReadOnlyList<string>> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Alias, string Id), MessageBodyRead> _reads = [];

    public IReadOnlyDictionary<(string Alias, string Id), MessageBodyRead> Reads => _reads;
    public InboxWriteResult CheckResult { get; set; } = InboxWriteResult.Saved;
    public InboxWriteFence? LastFence { get; private set; }

    public void Schedule(string alias, params string[] messageIds) => _pending[alias] = messageIds;

    public Task<IReadOnlyList<string>> ListPendingAsync(string alias, int max, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>(_pending.GetValueOrDefault(alias, []).Take(max).ToArray());
    }

    public Task<InboxWriteResult> CheckAsync(string alias, InboxWriteFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(fence.OwnerId == owner ? CheckResult : InboxWriteResult.LeaseLost);
    }

    public async Task<InboxWriteResult> SaveAsync(string alias, IReadOnlyList<MessageBodyRead> reads, InboxWriteFence fence, CancellationToken ct)
    {
        var check = await CheckAsync(alias, fence, ct);
        if (check != InboxWriteResult.Saved)
            return check;

        LastFence = fence;
        foreach (var read in reads)
            _reads[(alias, read.MessageId)] = read;
        return InboxWriteResult.Saved;
    }
}
