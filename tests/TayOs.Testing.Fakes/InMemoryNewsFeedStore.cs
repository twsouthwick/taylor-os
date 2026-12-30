using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's followed web feeds. Each change publishes <see cref="ChangeTopic.FeedSources"/>, as the real store does.
/// Lists order by group (ungrouped last), then title and ID, ordinally. It holds no local sources, ignores the local
/// IDs callers pass and returns <see cref="Digest"/> as is. Keep PostgreSQL tests for canonical-URL dedupe under
/// concurrency, collation and the owner lock.
/// </summary>
public sealed class InMemoryNewsFeedStore(Guid ownerId, IOwnerChangePublisher changes) : INewsFeedStore
{
    private readonly Lock _gate = new();
    private readonly List<NewsSubscriptionView> _feeds = [];
    private readonly Dictionary<Guid, (Guid Revision, string? Origin)> _access = [];
    // The listed URL each list feed was added from; it differs from the feed URL after a redirect.
    private readonly Dictionary<Guid, string> _entryUrls = [];

    private IReadOnlyList<NewsDigestEntry>? _digest;

    /// <summary>
    /// The saved entries <see cref="ReadDigestAsync"/> returns: those set here, or else those an
    /// <see cref="InMemoryNewsRefreshStore"/> saved.
    /// </summary>
    public IReadOnlyList<NewsDigestEntry> Digest
    {
        get => _digest ?? DigestSource?.Invoke() ?? [];
        set => _digest = value;
    }

    internal Func<IReadOnlyList<NewsDigestEntry>>? DigestSource { get; set; }

    /// <summary>Follows a feed without publishing a change, as if it was followed before the test.</summary>
    /// <param name="opmlEntryUrl">The URL the list names for a list feed, when it isn't <paramref name="feedUrl"/>.</param>
    public Guid Seed(string feedUrl, string title, string? group = null, bool paused = false, Guid? opmlListId = null,
        string? feedCredentialOrigin = null, string? opmlEntryUrl = null)
    {
        var id = Guid.NewGuid();
        lock (_gate)
        {
            _feeds.Add(new(id, feedUrl, title, null, group, paused, null, null, 1, OpmlListId: opmlListId));
            if (opmlListId is not null)
                _entryUrls[id] = opmlEntryUrl ?? feedUrl;
            // Like a saved row, a feed's revision is empty until a sign-in is saved for it or it's paused or resumed.
            _access[id] = (feedCredentialOrigin is null ? Guid.Empty : Guid.NewGuid(), feedCredentialOrigin);
        }
        return id;
    }

    /// <summary>The feed's current credential revision, which changes when it's paused or resumed.</summary>
    public Guid CredentialRevision(Guid id)
    {
        lock (_gate)
            return _access[id].Revision;
    }

    /// <summary>
    /// Gives the feed a new credential revision without publishing a change, as a reconnect saved on another instance
    /// whose change hasn't arrived yet.
    /// </summary>
    public Guid Reconnect(Guid id)
    {
        var revision = Guid.NewGuid();
        lock (_gate)
            _access[id] = (revision, _access[id].Origin);
        return revision;
    }

    /// <summary>The followed feed and its credential revision, or null when the owner doesn't follow it.</summary>
    internal (NewsSubscriptionView Feed, Guid Revision)? Find(Guid id)
    {
        lock (_gate)
            return _feeds.FirstOrDefault(feed => feed.Id == id) is { } feed ? (feed, _access[id].Revision) : null;
    }

    /// <summary>Records that the feed needs sign-in, as a refresh does when the publisher rejects its credential.</summary>
    internal void RequireSignIn(Guid id)
    {
        lock (_gate)
        {
            var index = _feeds.FindIndex(feed => feed.Id == id);
            _feeds[index] = _feeds[index] with { FeedSignInRequired = true };
        }
    }

    /// <summary>Records a refresh's outcome on the feed's row.</summary>
    internal void Refreshed(Guid id, string? error, DateTimeOffset? succeededAt)
    {
        lock (_gate)
        {
            var index = _feeds.FindIndex(feed => feed.Id == id);
            _feeds[index] = _feeds[index] with
            {
                RefreshError = error,
                LastSuccessfulRefreshAtUtc = succeededAt ?? _feeds[index].LastSuccessfulRefreshAtUtc
            };
        }
    }

    /// <summary>Removes the feeds a list added, as unfollowing the list does.</summary>
    public void RemoveListFeeds(Guid listId)
    {
        lock (_gate)
        {
            foreach (var feed in _feeds.Where(feed => feed.OpmlListId == listId).ToArray())
            {
                _feeds.Remove(feed);
                _access.Remove(feed.Id);
                _entryUrls.Remove(feed.Id);
            }
        }
    }

    /// <summary>The listed URLs a list's feeds came from, every followed URL, and the list's feed URLs.</summary>
    internal (HashSet<string> EntryUrls, HashSet<string> FollowedUrls, HashSet<string> MemberFeedUrls) ListState(Guid listId)
    {
        lock (_gate)
        {
            var members = _feeds.Where(feed => feed.OpmlListId == listId).ToArray();
            return (members.Where(feed => _entryUrls.ContainsKey(feed.Id)).Select(feed => _entryUrls[feed.Id])
                    .ToHashSet(StringComparer.Ordinal),
                _feeds.Select(feed => feed.FeedUrl).ToHashSet(StringComparer.Ordinal),
                members.Select(feed => feed.FeedUrl).ToHashSet(StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// Brings a list's feeds in line with a read, as the real store does: a feed the list added that now has a new
    /// listed URL keeps its row; without pending entries, feeds the list no longer names are removed; and named
    /// additions that nobody follows yet are added under the list. Returns the list's feed IDs.
    /// </summary>
    internal Guid[] SyncList(Guid listId, IReadOnlyCollection<string> entryUrls, IReadOnlyCollection<NewsOpmlAddition> additions,
        bool removeUnnamed)
    {
        lock (_gate)
        {
            var named = entryUrls.ToHashSet(StringComparer.Ordinal);
            foreach (var addition in additions.Where(addition => named.Contains(addition.EntryUrl)))
            {
                if (_feeds.FirstOrDefault(feed => feed.OpmlListId == listId && feed.FeedUrl == addition.Feed.Url) is { } member)
                    _entryUrls[member.Id] = addition.EntryUrl;
            }

            if (removeUnnamed)
            {
                foreach (var feed in _feeds.Where(feed => feed.OpmlListId == listId
                    && (!_entryUrls.TryGetValue(feed.Id, out var entry) || !named.Contains(entry))).ToArray())
                {
                    _feeds.Remove(feed);
                    _access.Remove(feed.Id);
                    _entryUrls.Remove(feed.Id);
                }
            }

            var claimed = _feeds.Where(feed => feed.OpmlListId == listId && _entryUrls.ContainsKey(feed.Id))
                .Select(feed => _entryUrls[feed.Id]).ToHashSet(StringComparer.Ordinal);
            var followed = _feeds.Select(feed => feed.FeedUrl).ToHashSet(StringComparer.Ordinal);
            foreach (var addition in additions)
            {
                if (named.Contains(addition.EntryUrl) && claimed.Add(addition.EntryUrl) && followed.Add(addition.Feed.Url))
                {
                    var id = Guid.NewGuid();
                    _feeds.Add(new(id, addition.Feed.Url, addition.Feed.Metadata.Title, addition.Feed.Metadata.SiteUrl,
                        addition.Group, false, null, null, 1, OpmlListId: listId));
                    _access[id] = (Guid.Empty, null);
                    _entryUrls[id] = addition.EntryUrl;
                }
            }

            return [.. _feeds.Where(feed => feed.OpmlListId == listId).Select(feed => feed.Id).Order()];
        }
    }

    /// <summary>The listed URL a list feed was added from, or null for a direct feed.</summary>
    public string? OpmlEntryUrl(Guid id)
    {
        lock (_gate)
            return _entryUrls.GetValueOrDefault(id);
    }

    public Task<IReadOnlyList<NewsSubscriptionView>> ListAsync(IReadOnlyCollection<Guid> localIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<NewsSubscriptionView>>([.. _feeds
                .OrderBy(feed => feed.Group is null).ThenBy(feed => feed.Group, StringComparer.Ordinal)
                .ThenBy(feed => feed.Title, StringComparer.Ordinal).ThenBy(feed => feed.Id)]);
    }

    public Task<bool> AnyAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_feeds.Count != 0);
    }

    public Task<IReadOnlyList<NewsDigestEntry>> ReadDigestAsync(IReadOnlyCollection<Guid> localIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Digest);
    }

    /// <summary>How many times News looked up which of a batch of URLs the owner already follows.</summary>
    public int ExistingLookups => Volatile.Read(ref _existingLookups);

    private int _existingLookups;

    public Task<IReadOnlySet<string>> ExistingAsync(IReadOnlyCollection<string> urls, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _existingLookups);
        lock (_gate)
            return Task.FromResult<IReadOnlySet<string>>(
                _feeds.Select(feed => feed.FeedUrl).Where(urls.Contains).ToHashSet(StringComparer.Ordinal));
    }

    public Task<IReadOnlyList<Guid>> InsertAsync(IReadOnlyList<NewsFeedToFollow> feeds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var added = new List<Guid>();
        lock (_gate)
        {
            var existing = _feeds.Select(feed => feed.FeedUrl).ToHashSet(StringComparer.Ordinal);
            foreach (var candidate in feeds.Where(candidate => existing.Add(candidate.Feed.Url)))
            {
                var id = Guid.NewGuid();
                _feeds.Add(new(id, candidate.Feed.Url, candidate.Feed.Metadata.Title, candidate.Feed.Metadata.SiteUrl,
                    candidate.Group, false, null, null, 1));
                _access[id] = (Guid.Empty, null);
                added.Add(id);
            }
        }
        if (added.Count != 0)
            changes.Publish(ownerId, ChangeTopic.FeedSources);
        return Task.FromResult<IReadOnlyList<Guid>>(added);
    }

    public Task<NewsEditResult> EditAsync(Guid id, uint version, string title, string? group, bool paused, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var index = _feeds.FindIndex(feed => feed.Id == id);
            if (index < 0)
                return Task.FromResult(NewsEditResult.Missing);
            var feed = _feeds[index];
            if (feed.Version != version)
                return Task.FromResult(NewsEditResult.Conflict);
            if (feed.IsPaused != paused)
                _access[id] = (Guid.NewGuid(), _access[id].Origin);
            _feeds[index] = feed with
            {
                Title = title, Group = string.IsNullOrEmpty(group) ? null : group, IsPaused = paused, Version = version + 1
            };
        }
        changes.Publish(ownerId, ChangeTopic.FeedSources);
        return Task.FromResult(NewsEditResult.Updated);
    }

    public Task<bool> RemoveAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_feeds.RemoveAll(feed => feed.Id == id && feed.OpmlListId is null) == 0)
                return Task.FromResult(false);
            _access.Remove(id);
        }
        changes.Publish(ownerId, ChangeTopic.FeedSources);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<NewsFollowedFeed>> ListFollowedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<NewsFollowedFeed>>([.. _feeds.OrderBy(feed => feed.Id)
                .Select(feed => new NewsFollowedFeed(feed.Id, feed.FeedUrl, feed.Title, _access[feed.Id].Revision,
                    feed.FeedSignInRequired, feed.IsPaused, _access[feed.Id].Origin))]);
    }

    public Task<bool> CanReadAsync(Guid id, Guid credentialRevision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_feeds.Any(feed => feed.Id == id && !feed.IsPaused && !feed.FeedSignInRequired
                && _access[id].Revision == credentialRevision));
    }
}
