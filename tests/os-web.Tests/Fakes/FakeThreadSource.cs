using TayOs.Services;

namespace TayOs.Tests.Fakes;

/// <summary>Owner-keyed synthetic threads, seeded in the order they should be returned.</summary>
internal sealed class FakeThreadSource : IMessageThreadSource
{
    private readonly TayOs.Services.ICurrentUser? currentUser;
    private readonly Dictionary<Guid, MessageThread[]> _threads;

    public FakeThreadSource(TayOs.Services.ICurrentUser? currentUser = null) : this(currentUser, [], [], [])
    {
    }

    private FakeThreadSource(TayOs.Services.ICurrentUser? currentUser, Dictionary<Guid, MessageThread[]> threads,
        List<Guid> reads, List<MessageThreadQuery> queries)
    {
        this.currentUser = currentUser;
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

    /// <summary>The same threads and records, read as <paramref name="user"/>, as a user scope would resolve the source.</summary>
    public FakeThreadSource For(TayOs.Services.ICurrentUser user) => new(user, _threads, Reads, Queries);

    private TayOs.Services.ICurrentUser User => currentUser ?? throw new InvalidOperationException("Read through For(user).");

    public Task<MessageThreadList> ListRecentThreadsAsync(MessageThreadQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Reads.Add(User.User.Id);
        Queries.Add(query);
        var threads = _threads.GetValueOrDefault(User.User.Id) ?? [];
        return Task.FromResult(new MessageThreadList(threads.Take(query.MaxThreads ?? int.MaxValue).ToArray(),
            threads.Select(thread => thread.Connection).Distinct().ToArray()));
    }

    public Task<MessageThread?> ReadThreadAsync(string threadKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_threads.GetValueOrDefault(User.User.Id)?.FirstOrDefault(thread => thread.Key == threadKey));
    }
}
