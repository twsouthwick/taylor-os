using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's saved News refresh state and entries, kept with the owner's <see cref="InMemoryNewsFeedStore"/> and
/// <see cref="InMemoryNewsFetchCredentials"/> as the real store keeps them on the same rows. Saves check the owner,
/// that the feed is active and that its credential revision still matches, then the lease (<see cref="LeaseHeld"/>).
/// An entry changes when its fields or its article's status change. Candidates are unread, retryable and new or
/// changed entries, up to 12; publisher-policy rechecks and article retention aren't modeled. There are no local
/// sources. Keep PostgreSQL tests for the content hash, candidate order and the row and lease locks.
/// </summary>
public sealed class InMemoryNewsRefreshStore : INewsRefreshStore
{
    private const int ArticlesPerFeedRefresh = 12;

    private readonly Guid _ownerId;
    private readonly IOwnerChangePublisher _changes;
    private readonly InMemoryNewsFeedStore _feeds;
    private readonly InMemoryNewsFetchCredentials _credentials;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, NewsRefreshState> _states = [];
    private readonly Dictionary<(Guid Subscription, string Key), Entry> _entries = [];
    private readonly List<(NewsRefreshFence Fence, Guid Id, NewsRefreshSave Save)> _saves = [];

    private sealed record Entry(FeedItem Item, string FeedTitle, SourceArticle? Article, bool FromPrivateFeed);

    public InMemoryNewsRefreshStore(Guid ownerId, IOwnerChangePublisher changes, InMemoryNewsFeedStore feeds,
        InMemoryNewsFetchCredentials credentials, TimeProvider? time = null)
    {
        _ownerId = ownerId;
        _changes = changes;
        _feeds = feeds;
        _credentials = credentials;
        _time = time ?? TimeProvider.System;
        feeds.DigestSource = ReadDigest;
    }

    /// <summary>Whether a save's job attempt still holds its lease. A save throws when this returns false.</summary>
    public Func<NewsRefreshFence, bool> LeaseHeld { get; set; } = _ => true;

    /// <summary>Thrown by the next save instead of saving, such as a transient database failure.</summary>
    public Exception? NextSaveFailure { get; set; }

    /// <summary>Each save that committed, in order.</summary>
    public IReadOnlyList<(NewsRefreshFence Fence, Guid Id, NewsRefreshSave Save)> Saves
    {
        get
        {
            lock (_gate)
                return [.. _saves];
        }
    }

    /// <summary>Records that an execution already saved the feed, as a crashed attempt leaves it.</summary>
    public void SeedRefreshed(Guid id, Guid executionId, Guid jobId, int changed, string? error = null, bool errorIsTransient = false)
    {
        lock (_gate)
            _states[id] = new(executionId, jobId, changed, error, errorIsTransient);
    }

    public Task<NewsRefreshState?> ReadAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_feeds.Find(id) is not ({ IsPaused: false } feed, var revision))
            return Task.FromResult<NewsRefreshState?>(null);
        NewsRefreshState saved;
        lock (_gate)
            saved = _states.GetValueOrDefault(id) ?? new(null, null, 0, null, false);
        return Task.FromResult<NewsRefreshState?>(saved with
        {
            CredentialRevision = revision,
            FeedSignInRequired = feed.FeedSignInRequired,
            FeedAccess = _credentials.View(id, NewsCredentialUse.Feed),
            ArticleAccess = _credentials.View(id, NewsCredentialUse.Article)
        });
    }

    public Task<NewsRefreshOutcome?> RefreshLocalAsync(NewsRefreshFence fence, Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireOwner(fence);
        return Task.FromResult<NewsRefreshOutcome?>(null);
    }

    public Task<NewsRefreshOutcome?> SaveAsync(NewsRefreshFence fence, Guid id, NewsRefreshSave save, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireOwner(fence);
        if (NextSaveFailure is { } failure)
        {
            NextSaveFailure = null;
            throw failure;
        }
        if (_feeds.Find(id) is not ({ IsPaused: false, FeedSignInRequired: false } feed, var revision)
            || revision != (save.Access?.Revision ?? Guid.Empty))
        {
            return Task.FromResult<NewsRefreshOutcome?>(null);
        }
        if (!LeaseHeld(fence))
            throw new OperationCanceledException("The news refresh was cancelled or lost its lease.", ct);

        var access = save.Access;
        int changed;
        lock (_gate)
        {
            changed = save.Error is null
                ? SaveEntries(id, feed.Title, save.Items ?? [], save.Articles ?? new Dictionary<string, SourceArticle>(),
                    access is { FeedOrigin: not null } or { FromInternalFeed: true })
                : 0;
            _states[id] = new(fence.ExecutionId, fence.JobId, changed, save.Error, save.ErrorIsTransient);
            _saves.Add((fence, id, save));
        }
        _feeds.Refreshed(id, save.Error, save.Error is null ? _time.GetUtcNow() : null);
        if (access is { FeedSignInRequired: true })
        {
            _feeds.RequireSignIn(id);
            _credentials.Expire(id, NewsCredentialUse.Feed, access.FeedOrigin);
        }
        if (access?.ExpiredArticleOrigin is { } expired)
            _credentials.Expire(id, NewsCredentialUse.Article, expired);
        _changes.Publish(_ownerId, ChangeTopic.News);
        if (access is { FeedSignInRequired: true } or { ExpiredArticleOrigin: not null })
            _changes.Publish(_ownerId, ChangeTopic.FeedSources);
        return Task.FromResult<NewsRefreshOutcome?>(new(changed, save.Error, save.ErrorIsTransient));
    }

    public Task<IReadOnlyCollection<NewsArticleCandidate>> ReadCandidatesAsync(Guid subscription,
        IReadOnlyCollection<FeedItem>? items, Func<string?, bool> usesPublisherExcerpt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_feeds.Find(subscription) is not ({ IsPaused: false }, _))
            return Task.FromResult<IReadOnlyCollection<NewsArticleCandidate>>([]);
        var candidates = new Dictionary<string, NewsArticleCandidate>();
        lock (_gate)
        {
            foreach (var ((id, key), entry) in _entries)
            {
                if (id == subscription && entry.Article is null or { Retryable: true } && candidates.Count < ArticlesPerFeedRefresh)
                    candidates[key] = new(key, entry.Item.Url, entry.Item.Excerpt);
            }
            foreach (var item in items ?? [])
            {
                if (candidates.ContainsKey(item.Key) || (candidates.Count < ArticlesPerFeedRefresh
                    && (!_entries.TryGetValue((subscription, item.Key), out var stored) || stored.Item.Url != item.Url
                        || stored.Article is null)))
                {
                    candidates[item.Key] = new(item.Key, item.Url, item.Excerpt);
                }
            }
        }
        return Task.FromResult<IReadOnlyCollection<NewsArticleCandidate>>(candidates.Values);
    }

    private int SaveEntries(Guid id, string feedTitle, IReadOnlyCollection<FeedItem> items,
        IReadOnlyDictionary<string, SourceArticle> articles, bool privateFeed)
    {
        var changed = new HashSet<string>();
        foreach (var item in items)
        {
            if (_entries.TryGetValue((id, item.Key), out var stored) && stored.Item == item && (!privateFeed || stored.FromPrivateFeed))
                continue;
            var article = stored is not null && stored.Item.Url == item.Url ? stored.Article : null;
            _entries[(id, item.Key)] = new(item, feedTitle, article, privateFeed || stored?.FromPrivateFeed == true);
            changed.Add(item.Key);
        }
        foreach (var (key, article) in articles)
        {
            if (_entries.TryGetValue((id, key), out var stored))
            {
                if (stored.Article?.Availability != article.Availability || stored.Article?.Reason != article.Reason)
                    changed.Add(key);
                _entries[(id, key)] = stored with { Article = article };
            }
        }
        return changed.Count;
    }

    private IReadOnlyList<NewsDigestEntry> ReadDigest()
    {
        lock (_gate)
            return [.. _entries.Select(pair => new NewsDigestEntry(pair.Key.Subscription, pair.Key.Key, pair.Value.Item.Title,
                pair.Value.FeedTitle, pair.Value.Item.Url, pair.Value.Item.Excerpt, pair.Value.Article?.Availability,
                pair.Value.Article?.Reason, pair.Value.Article?.CredentialOrigin, pair.Value.FromPrivateFeed))];
    }

    private void RequireOwner(NewsRefreshFence fence)
    {
        if (fence.OwnerId != _ownerId)
            throw new UnauthorizedAccessException("A job lease can only be used by its own user.");
    }
}
