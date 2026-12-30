using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's followed OPML lists. Each change publishes <see cref="ChangeTopic.FeedSources"/>, as the real store does.
/// Unfollowing a list removes the feeds it added from <paramref name="feeds"/>, when one is given. Syncs need
/// <paramref name="feeds"/>: they check the owner, that the list is still followed and then the lease
/// (<see cref="LeaseHeld"/>), and reconcile the list's feeds there. With <paramref name="data"/>, a save applies the
/// list provider's state update to the owner's database, keeping it only for a complete read, so conditional requests
/// work as they do with the real store. Keep PostgreSQL tests for the owner and row locks and for removing a dropped
/// feed's saved state.
/// </summary>
public sealed class InMemoryNewsOpmlListStore(Guid ownerId, IOwnerChangePublisher changes, InMemoryNewsFeedStore? feeds = null,
    TimeProvider? time = null, IUserData? data = null) : INewsOpmlListStore, INewsOpmlSyncStore
{
    private readonly Lock _gate = new();
    private readonly List<NewsOpmlListView> _lists = [];
    private readonly List<(NewsRefreshFence Fence, Guid Id, NewsOpmlSyncResult Result)> _syncs = [];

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

    /// <summary>Whether a sync's job attempt still holds its lease. A sync throws when this returns false.</summary>
    public Func<NewsRefreshFence, bool> LeaseHeld { get; set; } = _ => true;

    /// <summary>Every sync a refresh asked to save, in order, including one for a list that was unfollowed.</summary>
    public IReadOnlyList<(NewsRefreshFence Fence, Guid Id, NewsOpmlSyncResult Result)> Syncs
    {
        get
        {
            lock (_gate)
                return [.. _syncs];
        }
    }

    public Task<NewsOpmlSyncState?> ReadForSyncAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_lists.Any(list => list.Id == id))
                return Task.FromResult<NewsOpmlSyncState?>(null);
        }
        var (entries, followed, members) = Feeds.ListState(id);
        return Task.FromResult<NewsOpmlSyncState?>(new(entries, followed, members));
    }

    public Task<Guid[]> FailAsync(NewsRefreshFence fence, Guid id, string error, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Index(fence, id) is not { } index)
                return Task.FromResult<Guid[]>([]);
            _lists[index] = _lists[index] with { SyncError = error };
        }
        return Task.FromResult<Guid[]>([]);
    }

    public async Task<Guid[]> SaveAsync(NewsRefreshFence fence, Guid id, NewsOpmlSyncResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Guid[] members;
        lock (_gate)
        {
            _syncs.Add((fence, id, result));
            if (Index(fence, id) is null)
                return [];
        }
        if (data is not null && result.StateUpdate is not null)
        {
            await using var db = await data.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.ApplyFeedStateAsync(result.StateUpdate, complete: result.Pending == 0, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        lock (_gate)
        {
            if (Index(fence, id) is not { } index)
                return [];
            members = result.Reconcile
                ? Feeds.SyncList(id, result.EntryUrls, result.Additions, removeUnnamed: result.Pending == 0)
                : Feeds.SyncList(id, [], [], removeUnnamed: false);
            _lists[index] = _lists[index] with
            {
                Title = result.Reconcile ? result.Title ?? _lists[index].Title : _lists[index].Title,
                SyncError = result.Pending switch
                {
                    0 => null,
                    1 => "One listed feed couldn't be checked. It will be retried on the next refresh.",
                    var pending => $"{pending} listed feeds couldn't be checked. They will be retried on the next refresh."
                },
                LastSuccessfulSyncAtUtc = (time ?? TimeProvider.System).GetUtcNow()
            };
        }
        if (result.Reconcile)
            changes.Publish(ownerId, ChangeTopic.FeedSources);
        return members;
    }

    private InMemoryNewsFeedStore Feeds =>
        feeds ?? throw new InvalidOperationException("List syncs need the owner's feed store.");

    // Call under the gate. Returns null when the owner no longer follows the list.
    private int? Index(NewsRefreshFence fence, Guid id)
    {
        if (fence.OwnerId != ownerId)
            throw new UnauthorizedAccessException("A job lease can only be used by its own user.");
        var index = _lists.FindIndex(list => list.Id == id);
        if (index < 0)
            return null;
        if (!LeaseHeld(fence))
            throw new OperationCanceledException("The news refresh was cancelled or lost its lease.");
        return index;
    }
}
