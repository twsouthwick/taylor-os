using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's followed OPML lists. Each change publishes <see cref="ChangeTopic.FeedSources"/>, as the real store does.
/// Unfollowing a list removes the feeds it added from <paramref name="feeds"/>, when one is given. It doesn't model
/// list syncs or the owner lock.
/// </summary>
public sealed class InMemoryNewsOpmlListStore(Guid ownerId, IOwnerChangePublisher changes, InMemoryNewsFeedStore? feeds = null)
    : INewsOpmlListStore
{
    private readonly Lock _gate = new();
    private readonly List<NewsOpmlListView> _lists = [];

    /// <summary>Follows a list without publishing a change, as if it was followed before the test.</summary>
    public Guid Seed(string url, string title)
    {
        var id = Guid.NewGuid();
        lock (_gate)
            _lists.Add(new(id, url, title, null, null));
        return id;
    }

    public Task<IReadOnlyList<NewsOpmlListView>> ListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<NewsOpmlListView>>([.. _lists
                .OrderBy(list => list.Title, StringComparer.Ordinal).ThenBy(list => list.Id)]);
    }

    public Task<bool> AnyAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_lists.Count != 0);
    }

    public Task<bool> ExistsAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_lists.Any(list => list.Url == url));
    }

    public Task<bool> InsertAsync(string url, string title, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_lists.Any(list => list.Url == url))
                return Task.FromResult(false);
            _lists.Add(new(Guid.NewGuid(), url, title, null, null));
        }
        changes.Publish(ownerId, ChangeTopic.FeedSources);
        return Task.FromResult(true);
    }

    public Task<bool> RemoveAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_lists.RemoveAll(list => list.Id == id) == 0)
                return Task.FromResult(false);
        }
        feeds?.RemoveListFeeds(id);
        changes.Publish(ownerId, ChangeTopic.FeedSources);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<NewsFollowedList>> ListFollowedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<NewsFollowedList>>([.. _lists.OrderBy(list => list.Id)
                .Select(list => new NewsFollowedList(list.Id, list.Url, list.Title))]);
    }

    public Task<bool> IsActiveAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_lists.Any(list => list.Id == id));
    }
}
