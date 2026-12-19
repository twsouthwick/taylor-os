using TayOs.Services;

namespace TayOs.Tests.Fakes;

/// <summary>Owner-keyed synthetic threads, seeded in the order they should be returned.</summary>
internal sealed class FakeThreadSource(TayOs.Services.ICurrentUser currentUser) : IMessageThreadSource
{
    private readonly Dictionary<Guid, MessageThread[]> _threads = [];

    public List<Guid> Reads { get; } = [];
    public List<MessageThreadQuery> Queries { get; } = [];

    public FakeThreadSource Add(Guid owner, params MessageThread[] threads)
    {
        _threads.Add(owner, threads);
        return this;
    }

    public Task<MessageThreadList> ListRecentThreadsAsync(MessageThreadQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Reads.Add(currentUser.User.Id);
        Queries.Add(query);
        var threads = _threads.GetValueOrDefault(currentUser.User.Id) ?? [];
        return Task.FromResult(new MessageThreadList(threads.Take(query.MaxThreads ?? int.MaxValue).ToArray(),
            threads.Select(thread => thread.Connection).Distinct().ToArray()));
    }

    public Task<MessageThread?> ReadThreadAsync(string threadKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_threads.GetValueOrDefault(currentUser.User.Id)?.FirstOrDefault(thread => thread.Key == threadKey));
    }
}
