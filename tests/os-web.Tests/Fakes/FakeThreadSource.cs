using TayOs.Services;

namespace TayOs.Tests.Fakes;

/// <summary>Owner-keyed synthetic threads, seeded in the order they should be returned.</summary>
internal sealed class FakeThreadSource : IMessageThreadSource
{
    private readonly Guid? _owner;
    private readonly Dictionary<Guid, MessageThread[]> _threads;

    public FakeThreadSource(Guid? owner = null) : this(owner, [], [], [])
    {
    }

    private FakeThreadSource(Guid? owner, Dictionary<Guid, MessageThread[]> threads,
        List<Guid> reads, List<MessageThreadQuery> queries)
    {
        _owner = owner;
        _threads = threads;
        Reads = reads;
        Queries = queries;
    }

    public List<Guid> Reads { get; }
    public List<MessageThreadQuery> Queries { get; }

    public FakeThreadSource Add(Guid owner, params MessageThread[] threads)
    {
        _threads.Add(owner, threads);
        return this;
    }

    /// <summary>Replaces the owner's threads.</summary>
    public void Set(Guid owner, params MessageThread[] threads) => _threads[owner] = threads;

    /// <summary>The same threads and records, read as <paramref name="owner"/>'s user would read its source.</summary>
    public FakeThreadSource For(Guid owner) => new(owner, _threads, Reads, Queries);

    private Guid Owner => _owner ?? throw new InvalidOperationException("Read through For(owner).");

    public Task<MessageThreadList> ListRecentThreadsAsync(MessageThreadQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Reads.Add(Owner);
        Queries.Add(query);
        var threads = _threads.GetValueOrDefault(Owner) ?? [];
        return Task.FromResult(new MessageThreadList(threads.Take(query.MaxThreads ?? int.MaxValue).ToArray(),
            threads.Select(thread => thread.Connection).Distinct().ToArray()));
    }

    public Task<MessageThread?> ReadThreadAsync(string threadKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_threads.GetValueOrDefault(Owner)?.FirstOrDefault(thread => thread.Key == threadKey));
    }
}
